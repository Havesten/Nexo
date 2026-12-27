using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Download;

namespace Nexo.Desktop.ViewModels;

public sealed record DownloadNodeOption(string Title, DownloadNodePin? Pin);

public sealed partial class DownloadNodeRow : ObservableObject
{
    private readonly Action<DownloadNodeRow, DownloadNodePin?> _commit;
    public string Host { get; }
    public string Group { get; }
    public string Summary { get; }
    public IReadOnlyList<DownloadNodeOption> Options { get; }
    [ObservableProperty] private DownloadNodeOption? _selection;

    internal DownloadNodeRow(OfficialDownloadNodes.Target source, string group, DownloadNode[] nodes,
        DownloadNodePin? pin, Action<DownloadNodeRow, DownloadNodePin?> commit)
    {
        Host = source.Host;
        Group = group;
        _commit = commit;
        var list = new List<DownloadNodeOption> { new(UiText.Get("自动"), null) };
        var best = OfficialDownloadNodes.Best(nodes, speed: true).FirstOrDefault();
        var dual = best is { IPv4: not null, IPv6: not null } ? best : pin is { IPv4: not null, IPv6: not null } ? pin : null;
        if (dual is not null) list.Add(new($"IPv4 {dual.IPv4}　IPv6 {dual.IPv6}", dual));
        foreach (var node in nodes.Where(n => n.Successes > 0))
        {
            var address = node.Address.ToString();
            var single = node.IsV6 ? new DownloadNodePin(Host, null, address) : new DownloadNodePin(Host, address, null);
            list.Add(new($"{(node.IsV6 ? "IPv6" : "IPv4")} {address}（{Describe(node)}）", single));
        }
        if (pin is not null && list.All(o => o.Pin != pin))
            list.Add(new(string.Join(", ", OfficialDownloadNodes.Addresses(pin).Select(a => a.ToString())), pin));
        Options = list;
        _selection = list.First(o => o.Pin == pin);
        var selected = nodes.Where(n => n.Successes > 0).OrderByDescending(n => n.BytesPerSecond ?? 0)
            .ThenBy(n => n.MedianMs).FirstOrDefault();
        Summary = selected is not null ? Describe(selected) : nodes.Length > 0 ? UiText.Get("超时") : "";
    }

    private static string Describe(DownloadNode node) => $"{node.MedianMs:0.#} ms　{node.Successes}/{OfficialDownloadNodes.Rounds}" +
        (node.BytesPerSecond is { } speed ? $"　{speed / 1048576d:0.00} MiB/s" : "");

    partial void OnSelectionChanged(DownloadNodeOption? value)
    {
        if (value is not null && Options.Contains(value)) _commit(this, value.Pin);
    }
}

public sealed partial class MainWindowViewModel
{
    private CancellationTokenSource? _nodeTestCts;
    private DownloadNode[] _downloadNodeResults = [];
    [ObservableProperty] private IReadOnlyList<DownloadNodeRow> _downloadNodeRows = [];
    [ObservableProperty] private bool _downloadNodeProxyWarning;
    [ObservableProperty] private string _downloadNodeStatus = "";
    [ObservableProperty] private double _downloadNodeProgress;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanTestDownloadNodes))]
    private bool _isTestingDownloadNodes;
    public bool CanTestDownloadNodes => !IsTestingDownloadNodes;
    public bool DownloadNodesEnabled => GlobalSettings.Network.UseDownloadNodes;

    private void ReloadDownloadNodes()
    {
        var network = GlobalSettings.Network;
        OnPropertyChanged(nameof(DownloadNodesEnabled));
        if (!IsSetupSource || !IsSettingsPage) return;
        var rows = new List<DownloadNodeRow>();
        var group = "";
        foreach (var target in OfficialDownloadNodes.Targets)
        {
            rows.Add(new(target, target.Group == group ? "" : UiText.Get(target.Group),
                _downloadNodeResults.Where(n => n.Host == target.Host).ToArray(),
                network.DownloadNodes?.FirstOrDefault(x => x.Host == target.Host),
                (row, pin) => _ = SetDownloadNodeAsync(row, pin)));
            group = target.Group;
        }
        DownloadNodeRows = rows;
        _ = RunPageTaskAsync(async () =>
        {
            var proxy = await Task.Run(() => OfficialDownloadNodes.IsProxied(network, "piston-meta.mojang.com"));
            if (ReferenceEquals(rows, DownloadNodeRows)) DownloadNodeProxyWarning = proxy;
        });
    }

    private async Task SetDownloadNodeAsync(DownloadNodeRow row, DownloadNodePin? pin)
    {
        if (IsTestingDownloadNodes || !DownloadNodeRows.Contains(row) || !IsSetupSource || !IsSettingsPage) return;
        await UpdateNodesAsync(network =>
        {
            var pins = (network.DownloadNodes ?? []).Where(p => p.Host != row.Host).ToList();
            if (pin is not null) pins.Add(pin);
            return network with { DownloadNodes = pins.ToArray(), UseDownloadNodes = pin is not null || network.UseDownloadNodes };
        });
    }

    private async Task UpdateNodesAsync(Func<NetworkSettings, NetworkSettings> change)
    {
        try
        {
            GlobalSettings = await _settings.UpdateAsync(s => s with { Network = change(s.Network) }, _lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { ShowToast(ex.Message, isError: true); }
        finally { ReloadDownloadNodes(); }
    }

    [RelayCommand]
    private Task ToggleDownloadNodesAsync()
    {
        if (IsTestingDownloadNodes) return Task.CompletedTask;
        if (!DownloadNodesEnabled && GlobalSettings.Network.DownloadNodes is not { Length: > 0 })
        {
            DownloadNodeStatus = UiText.Get("请先测试节点延迟。");
            OnPropertyChanged(nameof(DownloadNodesEnabled));
            return Task.CompletedTask;
        }
        return UpdateNodesAsync(n => n with { UseDownloadNodes = !n.UseDownloadNodes });
    }

    [RelayCommand]
    private async Task ClearDownloadNodesAsync()
    {
        if (IsTestingDownloadNodes) return;
        ClearNodeMeasurements();
        await UpdateNodesAsync(n => n with { UseDownloadNodes = false, DownloadNodes = null });
    }

    private void ClearNodeMeasurements()
    {
        _downloadNodeResults = [];
        DownloadNodeStatus = "";
        DownloadNodeProgress = 0;
    }

    [RelayCommand]
    private void CancelNodeTest() => _nodeTestCts?.Cancel();

    [RelayCommand]
    private Task MeasureNodeLatencyAsync() => RunNodeTestAsync(false);

    [RelayCommand]
    private Task MeasureNodeSpeedAsync() => RunNodeTestAsync(true);

    private async Task RunNodeTestAsync(bool speed)
    {
        if (!IsSettingsPage || !IsSetupSource || IsTestingDownloadNodes) return;
        if (speed && OfficialDownloadNodes.Candidates(_downloadNodeResults).Length == 0)
        {
            DownloadNodeStatus = UiText.Get("请先测试节点延迟。");
            return;
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _nodeTestCts = cts;
        var network = GlobalSettings.Network;
        IsTestingDownloadNodes = true;
        DownloadNodeProgress = 0;
        DownloadNodeStatus = UiText.Get(speed ? "节点测速" : "测试延迟");
        var progress = new Progress<NodeTestProgress>(p =>
        {
            if (_nodeTestCts != cts || cts.IsCancellationRequested || p.Total <= 0) return;
            var ratio = 100d * p.Done / p.Total;
            if (ratio < DownloadNodeProgress) return;
            DownloadNodeProgress = ratio;
            DownloadNodeStatus = $"{p.Host}（{p.Done}/{p.Total}）" +
                (p.Speed is { } rate ? $"　{rate / 1048576d:0.00} MiB/s" : "");
        });
        try
        {
            var results = await Task.Run(() => speed
                ? OfficialDownloadNodes.MeasureSpeedAsync(_downloadNodeResults, network, progress, cts.Token)
                : OfficialDownloadNodes.MeasureLatencyAsync(network, progress, cts.Token), cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            var pins = OfficialDownloadNodes.Best(results, speed);
            if (pins.Length > 0 && (!speed || results.Any(n => n.BytesPerSecond is > 0)))
            {
                GlobalSettings = await _settings.UpdateAsync(s => s.Network != network
                    ? throw new InvalidOperationException(UiText.Get("网络设置已变更，请重新测试。"))
                    : s with { Network = s.Network with { UseDownloadNodes = true, DownloadNodes = pins } }, cts.Token);
                DownloadNodeStatus = UiText.Text("已优选 {0} 个域名的下载节点。", pins.Length);
            }
            else DownloadNodeStatus = UiText.Get("本次没有可用结果，保留原设置。");
            _downloadNodeResults = results;
            DownloadNodeProgress = 100;
            ReloadDownloadNodes();
        }
        catch (Exception) when (cts.IsCancellationRequested)
        {
            DownloadNodeStatus = UiText.Get("已取消");
            DownloadNodeProgress = 0;
        }
        catch (Exception ex) { DownloadNodeStatus = ex.Message; }
        finally
        {
            _nodeTestCts = null;
            IsTestingDownloadNodes = false;
        }
    }
}
