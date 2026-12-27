using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Nexo.Core.Minecraft;

/// <summary>Small RFC 8484 resolver used by direct launcher connections.</summary>
internal static class DohAddressResolver
{
    private static readonly Uri[] Endpoints =
    [
        new("https://doh.pub/dns-query"),
        new("https://doh.pysio.online/dns-query"),
        new("https://cloudflare-dns.com/dns-query")
    ];

    private static readonly HttpClient Client = CreateClient();
    private static readonly ConcurrentDictionary<string, CacheEntry> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, SrvCacheEntry> SrvCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (IPAddress Ip, DateTimeOffset ExpiresAt)> SuccessfulIpCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly int[] ServerWeights = [10, 8, 6];

    internal static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var endpoint = context.DnsEndPoint;
        if (IPAddress.TryParse(endpoint.Host, out var literal))
            return new NetworkStream(await ConnectSocketAsync(literal, endpoint.Port, ct).ConfigureAwait(false), ownsSocket: true);

        var addresses = await ResolveAsync(endpoint.Host, ct).ConfigureAwait(false);
        if (addresses.Length == 0)
            throw new HttpRequestException($"Unable to resolve {endpoint.Host}.");

        // PCL-style 10-minute successful IP cache: prioritize last-known-good IP first
        var connKey = $"{endpoint.Host}:{endpoint.Port}";
        if (SuccessfulIpCache.TryGetValue(connKey, out var good) && good.ExpiresAt > DateTimeOffset.UtcNow)
        {
            addresses = addresses.OrderByDescending(a => a.Equals(good.Ip)).ToArray();
        }

        using var race = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var attempts = addresses.Take(8).Select((address, index) => ConnectDelayedAsync(
            address, endpoint.Port, index == 0 ? 0 : Math.Min(index * 100, 500), race.Token)).ToHashSet();
        Exception? lastError = null;
        while (attempts.Count > 0)
        {
            var completed = await Task.WhenAny(attempts).ConfigureAwait(false);
            attempts.Remove(completed);
            try
            {
                var socket = await completed.ConfigureAwait(false);
                race.Cancel();
                if (socket.RemoteEndPoint is IPEndPoint remote)
                    SuccessfulIpCache[connKey] = (remote.Address, DateTimeOffset.UtcNow.AddMinutes(10));
                foreach (var remaining in attempts) _ = DisposeLateSocketAsync(remaining);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { lastError = ex; }
        }

        ct.ThrowIfCancellationRequested();
        throw new HttpRequestException($"Unable to connect to {endpoint.Host}:{endpoint.Port}.", lastError);
    }

    // Race the two preferred families. The HTTP handler still authenticates the
    // requested host. Other domains and proxy connections follow their normal path.
    internal static async ValueTask<Stream> ConnectPreferredAsync(SocketsHttpConnectionContext context,
        IReadOnlyDictionary<string, IPAddress[]> preferred, bool useDoh, CancellationToken ct)
    {
        var endpoint = context.DnsEndPoint;
        if (endpoint.Port == 443 && preferred.TryGetValue(endpoint.Host, out var addresses)
            && string.Equals(context.InitialRequestMessage.RequestUri?.IdnHost, endpoint.Host, StringComparison.OrdinalIgnoreCase))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(2500);
            var active = addresses.Select(a => ConnectSocketAsync(a, endpoint.Port, timeout.Token)).ToList();
            try
            {
                while (active.Count > 0)
                {
                    var first = await Task.WhenAny(active).ConfigureAwait(false);
                    active.Remove(first);
                    try { return new NetworkStream(await first.ConfigureAwait(false), ownsSocket: true); }
                    catch (Exception ex) when (ex is SocketException or OperationCanceledException) { }
                }
            }
            finally
            {
                timeout.Cancel();
                foreach (var attempt in active) _ = DisposeLateSocketAsync(attempt);
            }
        }

        ct.ThrowIfCancellationRequested();
        if (useDoh) return await ConnectAsync(context, ct).ConfigureAwait(false);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    internal static async Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var literal)) return [literal];
        var key = host.TrimEnd('.');
        if (Cache.TryGetValue(key, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
            return cached.Addresses;
        if (cached is not null) Cache.TryRemove(key, out _);

        // PCL WeightedDnsRacerClient style: race top 2 weighted DoH endpoints concurrently
        var orderedIndices = Enumerable.Range(0, Endpoints.Length)
            .OrderByDescending(i => Volatile.Read(ref ServerWeights[i]))
            .ToArray();

        using (var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            raceCts.CancelAfter(TimeSpan.FromSeconds(2.5));
            var raceTasks = orderedIndices.Take(2)
                .Select(idx => QueryEndpointBothAsync(idx, Endpoints[idx], key, raceCts.Token))
                .ToList();

            while (raceTasks.Count > 0)
            {
                var done = await Task.WhenAny(raceTasks).ConfigureAwait(false);
                raceTasks.Remove(done);
                var res = await done.ConfigureAwait(false);
                if (res is { Addresses.Length: > 0 })
                {
                    raceCts.Cancel();
                    if (Volatile.Read(ref ServerWeights[res.Value.Index]) < 255)
                        Interlocked.Increment(ref ServerWeights[res.Value.Index]);
                    Cache[key] = new CacheEntry(res.Value.Addresses, DateTimeOffset.UtcNow.AddSeconds(res.Value.Ttl));
                    TrimCache();
                    return res.Value.Addresses;
                }
            }
        }

        // Fallback to remaining DoH endpoint if top-2 both failed
        if (orderedIndices.Length > 2)
        {
            using var fallbackCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            fallbackCts.CancelAfter(TimeSpan.FromSeconds(2.5));
            var res = await QueryEndpointBothAsync(orderedIndices[2], Endpoints[orderedIndices[2]], key, fallbackCts.Token).ConfigureAwait(false);
            if (res is { Addresses.Length: > 0 })
            {
                Cache[key] = new CacheEntry(res.Value.Addresses, DateTimeOffset.UtcNow.AddSeconds(res.Value.Ttl));
                TrimCache();
                return res.Value.Addresses;
            }
        }

        try
        {
            var systemAddresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            return systemAddresses.Distinct().ToArray();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            throw new HttpRequestException($"DoH and system DNS could not resolve {host}.", ex);
        }
    }

    internal static async Task<IReadOnlyList<MinecraftSrvRecord>> ResolveMinecraftSrvAsync(string host, CancellationToken ct)
    {
        var name = $"_minecraft._tcp.{host.TrimEnd('.') }";
        if (SrvCache.TryGetValue(name, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
            return cached.Records;
        if (cached is not null) SrvCache.TryRemove(name, out _);

        foreach (var server in Endpoints)
        {
            ct.ThrowIfCancellationRequested();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(2.5));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, server);
                request.Headers.Accept.ParseAdd("application/dns-message");
                request.Content = new ByteArrayContent(BuildQuery(name, DnsRecordType.Srv));
                request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message");
                using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentType?.MediaType is { } mediaType
                    && !string.Equals(mediaType, "application/dns-message", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("DoH server returned an unexpected content type.");

                var bytes = await response.Content.ReadAsByteArrayAsync(budget.Token).ConfigureAwait(false);
                var result = ParseSrvResponse(bytes);
                var usable = OrderSrvRecords(result.Records);
                var ttl = result.Records.Count == 0 ? 30u : Math.Clamp(result.Ttl, 15u, 600u);
                SrvCache[name] = new SrvCacheEntry(usable, DateTimeOffset.UtcNow.AddSeconds(ttl));
                TrimCache();
                return usable;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }

        return Array.Empty<MinecraftSrvRecord>();
    }

    internal static byte[] BuildSrvQueryForTest(string host) =>
        BuildQuery($"_minecraft._tcp.{host.TrimEnd('.')}", DnsRecordType.Srv);

    internal static IReadOnlyList<MinecraftSrvRecord> ParseSrvResponseForTest(byte[] message) =>
        ParseSrvResponse(message).Records;

    internal static IReadOnlyList<MinecraftSrvRecord> OrderSrvRecordsForTest(
        IReadOnlyList<MinecraftSrvRecord> records, Random random) => OrderSrvRecords(records, random);

    private static async Task<(int Index, IPAddress[] Addresses, uint Ttl)?> QueryEndpointBothAsync(
        int index, Uri server, string key, CancellationToken ct)
    {
        try
        {
            var ipv4Task = QueryAsync(server, key, DnsRecordType.A, ct);
            var ipv6Task = QueryAsync(server, key, DnsRecordType.Aaaa, ct);
            await Task.WhenAll(ipv4Task, ipv6Task).ConfigureAwait(false);
            var ipv4 = await ipv4Task.ConfigureAwait(false);
            var ipv6 = await ipv6Task.ConfigureAwait(false);
            var addresses = ipv6.Addresses.Concat(ipv4.Addresses).Distinct().ToArray();
            if (addresses.Length == 0) return null;
            var ttl = Math.Clamp(Math.Min(ipv4.Ttl == 0 ? 60u : ipv4.Ttl, ipv6.Ttl == 0 ? 60u : ipv6.Ttl), 15u, 600u);
            return (index, addresses, ttl);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
        catch { return null; }
    }

    private static async Task<(IPAddress[] Addresses, uint Ttl)> QueryAsync(
        Uri endpoint, string host, DnsRecordType type, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Accept.ParseAdd("application/dns-message");
        request.Content = new ByteArrayContent(BuildQuery(host, type));
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message");
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType is { } mediaType
            && !string.Equals(mediaType, "application/dns-message", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("DoH server returned an unexpected content type.");

        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return ParseResponse(bytes, type);
    }

    internal static byte[] BuildQueryForTest(string host, bool ipv6 = false) =>
        BuildQuery(host, ipv6 ? DnsRecordType.Aaaa : DnsRecordType.A);

    private static byte[] BuildQuery(string host, DnsRecordType type)
    {
        var ascii = new IdnMapping().GetAscii(host.TrimEnd('.'));
        var labels = ascii.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length == 0 || ascii.Length > 253 || labels.Any(label => label.Length is 0 or > 63))
            throw new InvalidDataException("Invalid DNS name.");

        using var stream = new MemoryStream(512);
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(header[2..4], 0x0100);
        BinaryPrimitives.WriteUInt16BigEndian(header[4..6], 1);
        stream.Write(header);
        foreach (var label in labels)
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            stream.WriteByte((byte)bytes.Length);
            stream.Write(bytes);
        }
        stream.WriteByte(0);
        Span<byte> question = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(question[..2], (ushort)type);
        BinaryPrimitives.WriteUInt16BigEndian(question[2..], 1);
        stream.Write(question);
        return stream.ToArray();
    }

    internal static IPAddress[] ParseResponseForTest(byte[] message, bool ipv6, out uint ttl) =>
        ParseResponse(message, ipv6 ? DnsRecordType.Aaaa : DnsRecordType.A, out ttl).Addresses;

    private static (IPAddress[] Addresses, uint Ttl) ParseResponse(byte[] bytes, DnsRecordType expectedType) =>
        ParseResponse(bytes, expectedType, out _);

    private static (IPAddress[] Addresses, uint Ttl) ParseResponse(byte[] bytes, DnsRecordType expectedType, out uint ttl)
    {
        ttl = 0;
        if (bytes.Length < 12) throw new InvalidDataException("Truncated DNS response.");
        var message = bytes.AsSpan();
        var flags = BinaryPrimitives.ReadUInt16BigEndian(message[2..4]);
        if ((flags & 0x8000) == 0 || (flags & 0x000f) != 0)
            throw new InvalidDataException("Invalid DNS response or non-success response code.");

        var questions = BinaryPrimitives.ReadUInt16BigEndian(message[4..6]);
        var answers = BinaryPrimitives.ReadUInt16BigEndian(message[6..8]);
        if (questions > 16 || answers > 4096) throw new InvalidDataException("DNS response record count exceeds limits.");
        var offset = 12;
        for (var i = 0; i < questions; i++)
        {
            SkipName(message, ref offset);
            EnsureAvailable(message, offset, 4);
            offset += 4;
        }

        var result = new List<IPAddress>();
        var minTtl = uint.MaxValue;
        for (var i = 0; i < answers; i++)
        {
            SkipName(message, ref offset);
            EnsureAvailable(message, offset, 10);
            var recordType = (DnsRecordType)BinaryPrimitives.ReadUInt16BigEndian(message[offset..(offset + 2)]);
            var recordClass = BinaryPrimitives.ReadUInt16BigEndian(message[(offset + 2)..(offset + 4)]);
            var recordTtl = BinaryPrimitives.ReadUInt32BigEndian(message[(offset + 4)..(offset + 8)]);
            var length = BinaryPrimitives.ReadUInt16BigEndian(message[(offset + 8)..(offset + 10)]);
            offset += 10;
            EnsureAvailable(message, offset, length);
            var addressLength = expectedType == DnsRecordType.A ? 4 : 16;
            if (recordClass == 1 && recordType == expectedType && length == addressLength)
            {
                result.Add(new IPAddress(message.Slice(offset, addressLength)));
                minTtl = Math.Min(minTtl, recordTtl);
            }
            offset += length;
        }

        ttl = result.Count == 0 ? 0 : minTtl;
        return (result.Distinct().ToArray(), ttl);
    }

    private static (IReadOnlyList<MinecraftSrvRecord> Records, uint Ttl) ParseSrvResponse(byte[] bytes)
    {
        if (bytes.Length < 12) throw new InvalidDataException("Truncated DNS response.");
        var message = bytes.AsSpan();
        var flags = BinaryPrimitives.ReadUInt16BigEndian(message[2..4]);
        if ((flags & 0x8000) == 0 || (flags & 0x000f) != 0)
            throw new InvalidDataException("Invalid DNS response or non-success response code.");

        var questions = BinaryPrimitives.ReadUInt16BigEndian(message[4..6]);
        var answers = BinaryPrimitives.ReadUInt16BigEndian(message[6..8]);
        if (questions > 16 || answers > 4096) throw new InvalidDataException("DNS response record count exceeds limits.");
        var offset = 12;
        for (var i = 0; i < questions; i++)
        {
            SkipName(message, ref offset);
            EnsureAvailable(message, offset, 4);
            offset += 4;
        }

        var records = new List<MinecraftSrvRecord>();
        var minTtl = uint.MaxValue;
        for (var i = 0; i < answers; i++)
        {
            SkipName(message, ref offset);
            EnsureAvailable(message, offset, 10);
            var type = BinaryPrimitives.ReadUInt16BigEndian(message[offset..(offset + 2)]);
            var recordClass = BinaryPrimitives.ReadUInt16BigEndian(message[(offset + 2)..(offset + 4)]);
            var recordTtl = BinaryPrimitives.ReadUInt32BigEndian(message[(offset + 4)..(offset + 8)]);
            var length = BinaryPrimitives.ReadUInt16BigEndian(message[(offset + 8)..(offset + 10)]);
            offset += 10;
            EnsureAvailable(message, offset, length);
            var recordEnd = offset + length;
            if (recordClass == 1 && type == (ushort)DnsRecordType.Srv)
            {
                if (length < 7) throw new InvalidDataException("Invalid DNS SRV record.");
                var priority = BinaryPrimitives.ReadUInt16BigEndian(message[offset..(offset + 2)]);
                var weight = BinaryPrimitives.ReadUInt16BigEndian(message[(offset + 2)..(offset + 4)]);
                var port = BinaryPrimitives.ReadUInt16BigEndian(message[(offset + 4)..(offset + 6)]);
                var nameOffset = offset + 6;
                var target = ReadDnsName(message, ref nameOffset);
                if (nameOffset > recordEnd || port == 0 && target != ".")
                    throw new InvalidDataException("Invalid DNS SRV record target or port.");
                records.Add(new MinecraftSrvRecord(priority, weight, port, target));
                minTtl = Math.Min(minTtl, recordTtl);
            }
            offset = recordEnd;
        }

        return (records, records.Count == 0 ? 0 : minTtl);
    }

    private static string ReadDnsName(ReadOnlySpan<byte> message, ref int offset)
    {
        var labels = new List<string>();
        var cursor = offset;
        var jumped = false;
        var jumps = 0;
        while (true)
        {
            EnsureAvailable(message, cursor, 1);
            var size = message[cursor++];
            if (size == 0)
            {
                if (!jumped) offset = cursor;
                return labels.Count == 0 ? "." : string.Join('.', labels);
            }
            if ((size & 0xc0) == 0xc0)
            {
                EnsureAvailable(message, cursor, 1);
                var pointer = ((size & 0x3f) << 8) | message[cursor++];
                if (pointer >= message.Length || ++jumps > 32)
                    throw new InvalidDataException("Malformed compressed DNS name.");
                if (!jumped) offset = cursor;
                cursor = pointer;
                jumped = true;
                continue;
            }
            if ((size & 0xc0) != 0 || size > 63 || cursor > message.Length - size)
                throw new InvalidDataException("Malformed DNS name.");
            labels.Add(Encoding.ASCII.GetString(message.Slice(cursor, size)));
            cursor += size;
            if (labels.Count > 127) throw new InvalidDataException("DNS name has too many labels.");
        }
    }

    private static IReadOnlyList<MinecraftSrvRecord> OrderSrvRecords(
        IReadOnlyList<MinecraftSrvRecord> records, Random? random = null)
    {
        random ??= Random.Shared;
        var ordered = new List<MinecraftSrvRecord>(records.Count);
        foreach (var group in records.Where(x => x.Target != ".")
                     .GroupBy(x => x.Priority).OrderBy(x => x.Key))
        {
            var pool = group.ToList();
            while (pool.Count > 0)
            {
                var total = pool.Sum(x => (int)x.Weight);
                var index = total <= 0
                    ? random.Next(pool.Count)
                    : SelectWeightedIndex(pool, total, random);
                ordered.Add(pool[index]);
                pool.RemoveAt(index);
            }
        }
        return ordered;
    }

    private static int SelectWeightedIndex(IReadOnlyList<MinecraftSrvRecord> records, int total, Random random)
    {
        var selected = random.Next(1, total + 1);
        var cumulative = 0;
        for (var i = 0; i < records.Count; i++)
        {
            cumulative += records[i].Weight;
            if (cumulative >= selected) return i;
        }
        return records.Count - 1;
    }

    private static void SkipName(ReadOnlySpan<byte> message, ref int offset)
    {
        var labels = 0;
        while (true)
        {
            EnsureAvailable(message, offset, 1);
            var size = message[offset++];
            if (size == 0) return;
            if ((size & 0xc0) == 0xc0)
            {
                EnsureAvailable(message, offset, 1);
                offset++;
                return;
            }
            if ((size & 0xc0) != 0 || size > 63 || ++labels > 127)
                throw new InvalidDataException("Malformed DNS name.");
            EnsureAvailable(message, offset, size);
            offset += size;
        }
    }

    private static void EnsureAvailable(ReadOnlySpan<byte> message, int offset, int length)
    {
        if (offset < 0 || length < 0 || offset > message.Length - length)
            throw new InvalidDataException("Truncated DNS record.");
    }

    private static async Task<Socket> ConnectDelayedAsync(IPAddress address, int port, int delayMs, CancellationToken ct)
    {
        if (delayMs > 0) await Task.Delay(delayMs, ct).ConfigureAwait(false);
        return await ConnectSocketAsync(address, port, ct).ConfigureAwait(false);
    }

    internal static async Task<Socket> ConnectSocketAsync(IPAddress address, int port, CancellationToken ct)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), ct).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task DisposeLateSocketAsync(Task<Socket> attempt)
    {
        try { (await attempt.ConfigureAwait(false)).Dispose(); }
        catch { }
    }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(3)
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4) };
    }

    private static void TrimCache()
    {
        var now = DateTimeOffset.UtcNow;
        if (Cache.Count > 512)
            foreach (var entry in Cache)
                if (entry.Value.ExpiresAt <= now) Cache.TryRemove(entry.Key, out _);
        while (Cache.Count > 512 && Cache.Keys.FirstOrDefault() is { } key)
            Cache.TryRemove(key, out _);

        if (SrvCache.Count > 512)
            foreach (var entry in SrvCache)
                if (entry.Value.ExpiresAt <= now) SrvCache.TryRemove(entry.Key, out _);
        while (SrvCache.Count > 512 && SrvCache.Keys.FirstOrDefault() is { } srvKey)
            SrvCache.TryRemove(srvKey, out _);
    }

    private enum DnsRecordType : ushort { A = 1, Srv = 33, Aaaa = 28 }
    private sealed record CacheEntry(IPAddress[] Addresses, DateTimeOffset ExpiresAt);
    private sealed record SrvCacheEntry(IReadOnlyList<MinecraftSrvRecord> Records, DateTimeOffset ExpiresAt);
}

internal sealed record MinecraftSrvRecord(int Priority, int Weight, int Port, string Target);
