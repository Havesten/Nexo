using System.Collections.Immutable;
using System.Globalization;
using System.Net;

namespace Nexo.Core.Minecraft;

internal readonly record struct MinecraftServerAddress(string Host, int Port, bool IsSrvTarget = false);

/// <summary>Parses Java server addresses and resolves Minecraft SRV records for server status checks.</summary>
internal static class MinecraftServerAddressResolver
{
    private const int DefaultPort = 25565;

    internal static (string Host, int Port, bool HasExplicitPort) Parse(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) throw new FormatException("服务器地址不能为空。");
        var address = input.Trim();
        var schemeIndex = address.IndexOf("://", StringComparison.Ordinal);
        if (schemeIndex > 0) address = address[(schemeIndex + 3)..];
        address = address.TrimEnd('/');
        if (address.Length == 0) throw new FormatException("服务器地址不能为空。");

        if (address[0] == '[')
        {
            var close = address.IndexOf(']');
            if (close < 0 || !IPAddress.TryParse(address[1..close], out var ipv6)
                || ipv6.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
                throw new FormatException("IPv6 服务器地址格式无效。");
            var suffix = address[(close + 1)..];
            if (suffix.Length == 0) return (ipv6.ToString(), DefaultPort, false);
            if (suffix[0] != ':' || suffix.Length == 1) throw new FormatException("服务器端口格式无效。");
            return (ipv6.ToString(), ParsePort(suffix[1..]), true);
        }

        if (IPAddress.TryParse(address, out var literal))
            return (literal.ToString(), DefaultPort, false);

        var firstColon = address.IndexOf(':');
        var lastColon = address.LastIndexOf(':');
        if (firstColon > 0 && firstColon == lastColon)
        {
            var portText = address[(lastColon + 1)..];
            if (portText.All(char.IsAsciiDigit))
                return (NormalizeHost(address[..lastColon]), ParsePort(portText), true);
        }

        return (NormalizeHost(address), DefaultPort, false);
    }

    internal static async Task<ImmutableArray<MinecraftServerAddress>> ResolveCandidatesAsync(
        string input, CancellationToken ct = default)
    {
        var parsed = Parse(input);
        if (parsed.HasExplicitPort || IPAddress.TryParse(parsed.Host, out _))
            return [new MinecraftServerAddress(parsed.Host, parsed.Port)];

        IReadOnlyList<MinecraftSrvRecord> srvRecords;
        try
        {
            srvRecords = await DohAddressResolver.ResolveMinecraftSrvAsync(parsed.Host, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { srvRecords = Array.Empty<MinecraftSrvRecord>(); }

        var candidates = srvRecords
            .Where(record => record.Port is > 0 and <= 65535 && record.Target != ".")
            .Select(record => new MinecraftServerAddress(NormalizeHost(record.Target), record.Port, IsSrvTarget: true))
            .ToList();
        if (!candidates.Any(candidate => candidate.Host.Equals(parsed.Host, StringComparison.OrdinalIgnoreCase)
                                        && candidate.Port == DefaultPort))
            candidates.Add(new MinecraftServerAddress(parsed.Host, DefaultPort));
        return candidates.ToImmutableArray();
    }

    internal static string NormalizeHost(string host)
    {
        var value = host.Trim().TrimEnd('.');
        if (IPAddress.TryParse(value, out var ip)) return ip.ToString();
        if (value.Length is 0 or > 253 || value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            || value.IndexOfAny([':', '/', '\\', '?', '#', '@', '[', ']']) >= 0)
            throw new FormatException("服务器主机名格式无效。");
        try { return new IdnMapping().GetAscii(value); }
        catch (ArgumentException ex) { throw new FormatException("服务器主机名格式无效。", ex); }
    }

    private static int ParsePort(string value)
    {
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535)
            throw new FormatException("服务器端口必须是 1 至 65535 之间的整数。");
        return port;
    }
}
