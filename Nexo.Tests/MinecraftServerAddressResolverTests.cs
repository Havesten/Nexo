using System.Buffers.Binary;
using System.Text;
using Nexo.Core.Minecraft;
using Xunit;

namespace Nexo.Tests;

public sealed class MinecraftServerAddressResolverTests
{
    [Theory]
    [InlineData("mc.example.com", "mc.example.com", 25565, false)]
    [InlineData("mc.example.com:25570", "mc.example.com", 25570, true)]
    [InlineData("https://mc.example.com:25570/", "mc.example.com", 25570, true)]
    [InlineData("[2001:db8::5]:25570", "2001:db8::5", 25570, true)]
    [InlineData("2001:db8::5", "2001:db8::5", 25565, false)]
    public void Parse_HandlesStandardAndIpv6Addresses(string input, string expectedHost, int expectedPort, bool explicitPort)
    {
        var parsed = MinecraftServerAddressResolver.Parse(input);

        Assert.Equal(expectedHost, parsed.Host);
        Assert.Equal(expectedPort, parsed.Port);
        Assert.Equal(explicitPort, parsed.HasExplicitPort);
    }

    [Fact]
    public void Parse_ConvertsInternationalizedDomainNamesToAscii()
    {
        var parsed = MinecraftServerAddressResolver.Parse("mc.例子.测试");

        Assert.Equal("mc.xn--fsqu00a.xn--0zwm56d", parsed.Host);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[2001:db8::1")]
    [InlineData("mc.example.com:0")]
    [InlineData("mc.example.com:65536")]
    [InlineData("mc.example.com:")]
    [InlineData("mc.example.com:port")]
    [InlineData("mc.example.com:1:2")]
    [InlineData("example.com/abc")]
    [InlineData("a@b.example.com")]
    public void Parse_RejectsInvalidAddresses(string input) =>
        Assert.ThrowsAny<FormatException>(() => MinecraftServerAddressResolver.Parse(input));

    [Fact]
    public void BuildSrvQuery_UsesMinecraftTcpServiceAndSrvRecordType()
    {
        var query = DohAddressResolver.BuildSrvQueryForTest("example.com");

        Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(4, 2)));
        var offset = 12;
        while (query[offset] != 0)
            offset += query[offset] + 1;
        offset++;
        Assert.Equal((ushort)33, BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(offset, 2)));
        Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(offset + 2, 2)));
        Assert.Contains(Encoding.ASCII.GetBytes("_minecraft"), query);
        Assert.Contains(Encoding.ASCII.GetBytes("_tcp"), query);
    }

    [Fact]
    public void ParseSrvResponse_ReadsCompressedTargetAndFiltersUnavailableService()
    {
        var response = BuildSrvResponse();

        var parsed = DohAddressResolver.ParseSrvResponseForTest(response);
        var records = DohAddressResolver.OrderSrvRecordsForTest(parsed, new Random(1));

        var record = Assert.Single(records);
        Assert.Equal(0, record.Priority);
        Assert.Equal(5, record.Weight);
        Assert.Equal(25571, record.Port);
        Assert.Equal("srv.example.com", record.Target);
    }

    [Fact]
    public void OrderSrvRecords_UsesPriorityBeforeWeightedChoiceAndSkipsUnavailableTarget()
    {
        var records = new[]
        {
            new MinecraftSrvRecord(20, 0, 25565, "later.example.com"),
            new MinecraftSrvRecord(5, 1, 25570, "preferred.example.com"),
            new MinecraftSrvRecord(5, 0, 25571, "fallback.example.com"),
            new MinecraftSrvRecord(0, 100, 25565, ".")
        };

        var ordered = DohAddressResolver.OrderSrvRecordsForTest(records, new Random(7));

        Assert.Equal(new[] { "preferred.example.com", "fallback.example.com", "later.example.com" },
            ordered.Select(record => record.Target));
    }

    private static byte[] BuildSrvResponse()
    {
        using var stream = new MemoryStream();
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(header[2..4], 0x8180);
        BinaryPrimitives.WriteUInt16BigEndian(header[4..6], 1);
        BinaryPrimitives.WriteUInt16BigEndian(header[6..8], 2);
        stream.Write(header);

        WriteName(stream, "_minecraft._tcp.example.com");
        WriteU16(stream, 33);
        WriteU16(stream, 1);

        // Owner name reuses the question name. SRV target reuses its example.com suffix.
        stream.WriteByte(0xc0);
        stream.WriteByte(0x0c);
        WriteU16(stream, 33);
        WriteU16(stream, 1);
        WriteU32(stream, 60);
        WriteU16(stream, 12);
        WriteU16(stream, 0);
        WriteU16(stream, 5);
        WriteU16(stream, 25571);
        stream.WriteByte(3);
        stream.Write(Encoding.ASCII.GetBytes("srv"));
        stream.WriteByte(0xc0);
        stream.WriteByte(0x1c); // example.com starts at byte 28 in the question name

        // The root target means the Minecraft service is unavailable and must be ignored.
        stream.WriteByte(0xc0);
        stream.WriteByte(0x0c);
        WriteU16(stream, 33);
        WriteU16(stream, 1);
        WriteU32(stream, 60);
        WriteU16(stream, 7);
        WriteU16(stream, 0);
        WriteU16(stream, 0);
        WriteU16(stream, 0);
        stream.WriteByte(0);
        return stream.ToArray();
    }

    private static void WriteName(Stream stream, string name)
    {
        foreach (var label in name.Split('.'))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            stream.WriteByte((byte)bytes.Length);
            stream.Write(bytes);
        }
        stream.WriteByte(0);
    }

    private static void WriteU16(Stream stream, ushort value)
    {
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteU32(Stream stream, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }
}
