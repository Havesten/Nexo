using System.Net;
using Nexo.Core.Configuration;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Download;
using Nexo.Core.Minecraft;
using Nexo.Desktop.ViewModels;
using Xunit;

namespace Nexo.Tests;

public sealed partial class NexoCoreTests
{
    private const string NodeHost = "piston-meta.mojang.com";

    [Fact]
    public void DownloadNodesRankByMedianAndSpeedIndependentlyForEachFamily()
    {
        var v4 = IPAddress.Parse("192.0.2.1");
        var v6 = IPAddress.Parse("2001:db8::1");
        var low = OfficialDownloadNodes.FromSamples(NodeHost, v4, [20, 2000, 3, 10]);
        Assert.Equal(15, low.MedianMs);
        Assert.Equal(4, low.Successes);
        var candidates = Enumerable.Range(2, 8).Select(i =>
            new DownloadNode(NodeHost, IPAddress.Parse($"192.0.2.{i}"), 20 + i, 21 + i, 12, 1000d / i))
            .Append(low).Append(new(NodeHost, v6, 500, 530, 15))
            .Append(OfficialDownloadNodes.FromSamples(NodeHost, IPAddress.Parse("192.0.2.100"), [])).ToArray();
        Assert.Equal(6, OfficialDownloadNodes.Candidates(candidates).Length);
        var latency = Assert.Single(OfficialDownloadNodes.Best(candidates, false));
        Assert.Equal(new DownloadNodePin(NodeHost, v4.ToString(), v6.ToString()), latency);
        var speed = Assert.Single(OfficialDownloadNodes.Best(candidates, true));
        Assert.Equal(new DownloadNodePin(NodeHost, "192.0.2.2", v6.ToString()), speed);
        Assert.Empty(OfficialDownloadNodes.Best([candidates[^1]], false));
        DownloadNodePin? selected = null;
        var row = new DownloadNodeRow(new("Minecraft", NodeHost), "Minecraft", candidates, speed, (_, p) => selected = p);
        Assert.Equal(speed, row.Selection?.Pin);
        row.Selection = row.Options.First(o => o.Pin?.IPv4 == v4.ToString() && o.Pin.IPv6 is null);
        Assert.Equal(v4.ToString(), selected?.IPv4);
        row.Selection = row.Options[0];
        Assert.Null(selected);
    }

    [Fact]
    public async Task DownloadNodesUseThreeBoundedSamplesAndRejectErrorPages()
    {
        var data = new byte[OfficialDownloadNodes.SampleLimit * 2];
        var streams = new List<MemoryStream>();
        var status = HttpStatusCode.OK;
        using var http = new HttpClient(new RecordingHttpHandler((request, _) =>
        {
            Assert.Equal(OfficialDownloadNodes.SampleLimit - 1, request.Headers.Range!.Ranges.Single().To);
            var stream = new CountingReadStream(data);
            streams.Add(stream);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StreamContent(stream) });
        }));
        var reports = new List<double>();
        var uri = new Uri($"https://{NodeHost}/mc/game/version_manifest_v2.json");
        var speed = await OfficialDownloadNodes.SampleAsync(http, uri, reports.Add, default);
        Assert.True(speed > 0);
        Assert.Equal(3, reports.Count);
        Assert.All(streams, s => Assert.Equal(OfficialDownloadNodes.SampleLimit, ((CountingReadStream)s).Total));
        status = HttpStatusCode.Forbidden;
        Assert.Equal(0, await OfficialDownloadNodes.SampleAsync(http, uri, _ => { }, default));
        using var source = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OfficialDownloadNodes.SampleAsync(http, uri, _ => source.Cancel(), source.Token));
    }

    private sealed class CountingReadStream(byte[] data) : MemoryStream(data)
    {
        internal long Total { get; private set; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = base.ReadAsync(buffer, cancellationToken);
            Total = Position;
            return n;
        }
    }

    [Fact]
    public async Task DownloadNodesExcludeUnknownHostsAndLocalAddressesFromSettingsAndPortableExport()
    {
        var settings = new GlobalSettingsService();
        var original = await settings.UpdateAsync(s => s with
        {
            Network = s.Network with
            {
                UseDownloadNodes = true, DownloadNodes =
                [
                    new("example.invalid", "192.0.2.2", null),
                    new("api.modrinth.com", "127.0.0.1", "::1"),
                    new("libraries.minecraft.net", "192.168.10.1", "fe80::1"),
                    new(NodeHost, "192.0.2.1", "2001:db8::1"),
                    new(NodeHost, "192.0.2.3", null)
                ]
            }
        });
        var read = await new GlobalSettingsService().GetAsync();
        Assert.True(read.Network.UseDownloadNodes);
        Assert.Equal("192.0.2.1", Assert.Single(read.Network.DownloadNodes!).IPv4);
        var export = GlobalSettingsService.ExportPortable(read);
        Assert.DoesNotContain("192.0.2.1", export);
        Assert.Equal(original.Network.DownloadNodes, GlobalSettingsService.ImportPortable(export, original).Network.DownloadNodes);
        Assert.True((await settings.ResetCategoryAsync("g_misc")).Network.UseDownloadNodes);
        var cleared = await settings.ResetCategoryAsync("g_source");
        Assert.Null(cleared.Network.DownloadNodes);
        Assert.False(cleared.Network.UseDownloadNodes);
    }

    [Fact]
    public async Task DownloadNodesRespectProxyAndRefreshPooledConnectionsOnlyWhenNeeded()
    {
        var service = new GlobalSettingsService();
        var created = 0;
        using var http = new HttpClient(new SettingsAwareHttpMessageHandler(service, _ =>
        {
            created++;
            return new RecordingHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        }));
        var url = $"https://{NodeHost}/";
        using var first = await http.GetAsync(url);
        var saved = await service.UpdateAsync(s => s with
        {
            Network = s.Network with { UseDownloadNodes = true, DownloadNodes = [new(NodeHost, "192.0.2.1", null)] }
        });
        using var second = await http.GetAsync(url);
        await service.UpdateAsync(s => s with { Language = "en-US" });
        using var unrelated = await http.GetAsync(url);
        Assert.Equal(2, created);
        var direct = saved.Network with { ProxyMode = ProxyMode.Direct, EnableDoH = false };
        var proxy = direct with { ProxyMode = ProxyMode.Custom, ProxyAddress = "http://127.0.0.1:8080" };
        using var handler = MinecraftLauncherFactory.CreateHandler(direct);
        using var proxied = MinecraftLauncherFactory.CreateHandler(proxy);
        Assert.NotNull(handler.ConnectCallback);
        Assert.Null(proxied.ConnectCallback);
        Assert.True(OfficialDownloadNodes.IsProxied(proxy, NodeHost));
        Assert.Empty(await OfficialDownloadNodes.MeasureLatencyAsync(proxy, null, default));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OfficialDownloadNodes.MeasureLatencyAsync(direct, null, cancelled.Token));
    }
}
