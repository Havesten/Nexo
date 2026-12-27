using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Nexo.Core.Minecraft;
using Nexo.Core.Contracts.Content;
using Xunit;

namespace Nexo.Tests;

public sealed class MinecraftServerProbeTests
{
    [Fact]
    public async Task ModernStatus_ReturnsMotdVersionAndPlayerCounts()
    {
        await using var server = new StatusFixture(legacy: false);

        var result = await MinecraftStatusClient.ProbeStatusAsync(server.Host, server.Port, server.Host, TimeSpan.FromSeconds(3));

        Assert.NotNull(result);
        Assert.Equal("Example World", result.Name);
        Assert.Equal("1.21.4", result.Version);
        Assert.Equal(3, result.PlayersOnline);
        Assert.Equal(20, result.PlayersMaximum);
        Assert.Equal(["Alex", "Steve"], result.PlayerSamples.ToArray());
        Assert.StartsWith("data:image/png;base64,", result.FaviconDataUri);
        await server.Completion;
    }

    [Fact]
    public async Task LegacyStatus_ReturnsMotdVersionAndPlayerCounts()
    {
        await using var server = new StatusFixture(legacy: true);

        var result = await MinecraftStatusClient.ProbeStatusAsync(server.Host, server.Port, server.Host, TimeSpan.FromSeconds(3));

        Assert.NotNull(result);
        Assert.Equal("Legacy World", result.Name);
        Assert.Equal("1.6.4", result.Version);
        Assert.Equal(2, result.PlayersOnline);
        Assert.Equal(12, result.PlayersMaximum);
        await server.Completion;
    }

    [Fact]
    public async Task ServerListUsesVirtualHostAndDisplaysTwoLinesWithFormattedText()
    {
        await using var server = new StatusFixture(legacy: false, list: true);
        var result = Assert.IsType<MinecraftServerStatus>(await MinecraftStatusClient.ProbeStatusAsync(
            server.Host, server.Port, "play.example.test", TimeSpan.FromSeconds(3)));
        await server.Completion;
        Assert.Equal("play.example.test", server.HandshakeHost);
        Assert.NotNull(result.RoundTripMs);
        Assert.Null(result.PlayersOnline);
        Assert.DoesNotContain("§", result.Name);
        var parts = MinecraftMotd.Read(result.StatusDescription);
        Assert.Equal("Hello World\n[Survival]", string.Concat(parts.Select(x => x.Text)));
        Assert.Equal(0xFFAA00, parts[0].Color);
        Assert.Equal(ServerTextStyle.Bold, parts[0].Style);
        Assert.Equal(0x4080FF, parts[1].Color);
        Assert.Equal(ServerTextStyle.Italic, parts[1].Style);
        Assert.Equal(0x55FF55, parts[^1].Color);
    }

    [Fact]
    public void MotdSupportsLegacyColorsAndBoundsUntrustedText()
    {
        var text = "§x§0§1§A§B§C§D§l§n红§rA§#deadbe§mB\r\n§o§kABC\u202e\nHidden";
        var runs = MinecraftMotd.Read(JsonSerializer.SerializeToElement(text));
        Assert.Equal("红AB\nABC", string.Concat(runs.Select(r => r.Text)));
        Assert.Equal(new ServerTextRun("红", 0x01ABCD, ServerTextStyle.Bold | ServerTextStyle.Underline), runs[0]);
        Assert.Equal(new ServerTextRun("A", null, ServerTextStyle.Normal), runs[1]);
        Assert.Equal(new ServerTextRun("B\n", 0xDEADBE, ServerTextStyle.Strikethrough), runs[2]);
        Assert.Equal(ServerTextStyle.Obfuscated | ServerTextStyle.Italic | ServerTextStyle.Strikethrough, runs[^1].Style);
        var many = string.Concat(Enumerable.Repeat("§cA§eB", 1000));
        Assert.Equal(128, MinecraftMotd.Read(JsonSerializer.SerializeToElement(many)).Length);
        var large = new string('a', 511) + "😀";
        Assert.Equal(511, Assert.Single(MinecraftMotd.Read(JsonSerializer.SerializeToElement(large))).Text.Length);
        var command = new { text = "<Button/>", clickEvent = new { action = "open_url", value = "ignored" } };
        Assert.Equal("<Button/>", Assert.Single(MinecraftMotd.Read(JsonSerializer.SerializeToElement(command))).Text);
    }

    [Theory]
    [InlineData(0, 5), InlineData(99, 5), InlineData(100, 4), InlineData(299, 4)]
    [InlineData(300, 3), InlineData(599, 3), InlineData(600, 2), InlineData(999, 2), InlineData(1000, 1)]
    public void ServerSignalFollowsLatencyThresholds(int latency, int expected)
    {
        var server = new ServerEntry("test", "localhost", true, LatencyMs: latency);
        Assert.Equal(expected, server.SignalLevel);
        Assert.Equal(0, (server with { IsOnline = false }).SignalLevel);
    }

    private sealed class StatusFixture : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _lifetime = new(TimeSpan.FromSeconds(5));
        private readonly bool _legacy;
        private readonly bool _list;
        internal string? HandshakeHost { get; private set; }

        public string Host => IPAddress.Loopback.ToString();
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public Task Completion { get; }

        public StatusFixture(bool legacy, bool list = false)
        {
            _legacy = legacy;
            _list = list;
            _listener.Start();
            Completion = ServeAsync();
        }

        private async Task ServeAsync()
        {
            if (_legacy)
            {
                using (var modernProbe = await _listener.AcceptTcpClientAsync(_lifetime.Token))
                {
                    // The legacy fixture closes the modern handshake so the probe falls back.
                    await ReadPacketAsync(modernProbe.GetStream(), _lifetime.Token);
                }

                using var legacyProbe = await _listener.AcceptTcpClientAsync(_lifetime.Token);
                var stream = legacyProbe.GetStream();
                var request = new byte[2];
                await stream.ReadExactlyAsync(request, _lifetime.Token);
                Assert.Equal(new byte[] { 0xfe, 0x01 }, request);
                var body = Encoding.BigEndianUnicode.GetBytes("§1\0" + "78\0" + "1.6.4\0" + "Legacy World\0" + "2\0" + "12");
                var response = new byte[body.Length + 3];
                response[0] = 0xff;
                BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(1), (ushort)(body.Length / 2));
                body.CopyTo(response, 3);
                await stream.WriteAsync(response, _lifetime.Token);
                return;
            }

            using var client = await _listener.AcceptTcpClientAsync(_lifetime.Token);
            var statusStream = client.GetStream();
            var hello = await ReadPacketAsync(statusStream, _lifetime.Token);
            Assert.True(hello.Length > 9);
            HandshakeHost = Encoding.UTF8.GetString(hello, 7, hello[6]);
            await ReadPacketAsync(statusStream, _lifetime.Token); // status request
            var json = JsonSerializer.SerializeToUtf8Bytes(new
            {
                version = new { name = "1.21.4", protocol = 769 },
                players = new
                {
                    online = 3,
                    max = 20,
                    sample = new[] { new { name = "Alex" }, new { name = "Steve" }, new { name = "§a" } }
                },
                description = new { text = "Example ", extra = new[] { new { text = "World" } } },
                favicon = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/wZcAAAAASUVORK5CYII="
            });
            if (_list)
            {
                json = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    version = new { name = "1.21.4", protocol = 769 },
                    description = new
                    {
                        text = "Hello ", color = "gold", bold = true,
                        extra = new[] { new { text = "World\n§a[Survival]\nThird", color = "#4080ff", bold = false, italic = true } }
                    }
                });
            }
            // Some vanilla servers wait for the Ping before replying to the status request.
            var ping = await ReadPacketAsync(statusStream, _lifetime.Token);
            Assert.Equal(9, ping.Length);
            Assert.Equal(1, ping[0]);
            using (var payload = new MemoryStream())
            {
                WriteVarInt(payload, 0);
                WriteVarInt(payload, json.Length);
                payload.Write(json);
                await WritePacketAsync(statusStream, payload.ToArray(), _lifetime.Token);
            }

            await WritePacketAsync(statusStream, ping, _lifetime.Token);
        }

        public ValueTask DisposeAsync()
        {
            _lifetime.Cancel();
            _listener.Stop();
            _lifetime.Dispose();
            return ValueTask.CompletedTask;
        }

        private static async Task<byte[]> ReadPacketAsync(Stream stream, CancellationToken ct)
        {
            var length = await ReadVarIntAsync(stream, ct);
            if (length is < 0 or > 65536) throw new InvalidDataException("Invalid test packet length.");
            var packet = new byte[length];
            await stream.ReadExactlyAsync(packet, ct);
            return packet;
        }

        private static async Task WritePacketAsync(Stream stream, byte[] payload, CancellationToken ct)
        {
            using var packet = new MemoryStream();
            WriteVarInt(packet, payload.Length);
            packet.Write(payload);
            await stream.WriteAsync(packet.ToArray(), ct);
        }

        private static async Task<int> ReadVarIntAsync(Stream stream, CancellationToken ct)
        {
            var result = 0;
            for (var shift = 0; shift < 35; shift += 7)
            {
                var next = new byte[1];
                await stream.ReadExactlyAsync(next, ct);
                result |= (next[0] & 0x7f) << shift;
                if ((next[0] & 0x80) == 0) return result;
            }

            throw new InvalidDataException("Invalid test VarInt.");
        }

        private static void WriteVarInt(Stream stream, int value)
        {
            var remaining = unchecked((uint)value);
            do
            {
                var next = (byte)(remaining & 0x7f);
                remaining >>= 7;
                stream.WriteByte(remaining == 0 ? next : (byte)(next | 0x80));
            } while (remaining != 0);
        }
    }
}
