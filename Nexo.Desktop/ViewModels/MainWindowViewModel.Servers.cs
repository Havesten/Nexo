using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Content;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private CancellationTokenSource? _serverChecks;
    private readonly SemaphoreSlim _serverSlots = new(5, 5);
    private long _refreshServersAfter;
    private long _serverQuery;
    private readonly Dictionary<int, long> _serverQueries = [];
    [ObservableProperty] private ServerEntry? _serverToRemove;
    [ObservableProperty] private bool _refreshingServers;
    public bool ConfirmingServerRemoval => ServerToRemove != null;
    public string ServerRemovalPrompt => ServerToRemove is { } server
        ? $"确定移除「{server.Name}」（{server.Address}）？" : "";
    public string ServerRefreshLabel => UiText.Get(RefreshingServers ? "正在刷新…" : "刷新在线状态");

    partial void OnRefreshingServersChanged(bool value) => OnPropertyChanged(nameof(ServerRefreshLabel));
    partial void OnServerToRemoveChanged(ServerEntry? value)
    {
        OnPropertyChanged(nameof(ConfirmingServerRemoval));
        OnPropertyChanged(nameof(ServerRemovalPrompt));
    }

    private void StopServerChecks()
    {
        _serverChecks?.Cancel();
        _serverChecks?.Dispose();
        _serverChecks = null;
        _serverQueries.Clear();
        RefreshingServers = false;
    }

    private void LeaveServers()
    {
        StopServerChecks();
        CancelEditServer();
        ServerToRemove = null;
        _refreshServersAfter = 0;
    }

    private async Task ReloadServerListAsync(Guid instance, int seq, CancellationToken ct)
    {
        StopServerChecks();
        var rows = await _content.GetServersAsync(instance, ct);
        if (ct.IsCancellationRequested || seq != _detailSeq || instance != SelectedInstance?.Id || !IsServersTab) return;
        Servers.Clear();
        foreach (var row in rows) Servers.Add(row);
        if (IsLaunchPage && Servers.Count > 0) _ = RunPageTaskAsync(() => CheckServersAsync(instance, seq));
    }

    private async Task CheckServersAsync(Guid instance, int seq)
    {
        var owner = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _serverChecks = owner;
        var ct = owner.Token;
        RefreshingServers = true;
        try
        {
            var rows = Servers.ToArray();
            var next = 0;
            async Task Worker()
            {
                while (next < rows.Length)
                {
                    ct.ThrowIfCancellationRequested();
                    var index = next++;
                    if (!_serverQueries.ContainsKey(index))
                        await UpdateServerStatusAsync(rows[index], index, instance, seq, false, ct);
                }
            }
            await Task.WhenAll(Enumerable.Range(0, Math.Min(rows.Length, 5)).Select(_ => Worker()));
        }
        finally
        {
            if (ReferenceEquals(_serverChecks, owner)) RefreshingServers = false;
        }
    }

    private async Task UpdateServerStatusAsync(ServerEntry row, int index, Guid instance, int seq, bool notify, CancellationToken ct)
    {
        var request = ++_serverQuery;
        _serverQueries[index] = request;
        if (notify && index < Servers.Count && Servers[index] == row)
            Servers[index] = row with { IsOnline = false, LatencyMs = null, PlayersSummary = null,
                Version = null, Description = null, PlayerSamples = [], Motd = [] };
        await _serverSlots.WaitAsync(ct);
        ServerEntry updated;
        try { updated = await _content.PingServerAsync(row, ct); }
        finally { _serverSlots.Release(); }
        if (ct.IsCancellationRequested || seq != _detailSeq || SelectedInstance?.Id != instance || !IsServersTab ||
            !IsLaunchPage || index >= Servers.Count || Servers[index].EntryIndex != row.EntryIndex ||
            !_serverQueries.TryGetValue(index, out var current) || current != request) return;
        Servers[index] = updated;
        if (notify) ShowToast(updated.IsOnline
            ? $"{updated.Name} 在线（{updated.LatencyMs} ms，{updated.PlayersSummary}）"
            : $"{updated.Name} {updated.PlayersSummary ?? "离线或连接超时"}");
    }

    [RelayCommand]
    private async Task PingAllServersAsync()
    {
        if (!IsServersTab || !IsLaunchPage || SelectedInstance is null) return;
        if (Environment.TickCount64 < _refreshServersAfter) { ShowToast("刷新太频繁了，请稍后再试"); return; }
        _refreshServersAfter = Environment.TickCount64 + 2000;
        CancelEditServer();
        ServerToRemove = null;
        await LoadSelectedInstanceDetailsAsync();
    }

    [RelayCommand]
    private async Task PingSingleServerAsync(ServerEntry? server)
    {
        if (server is null || _serverChecks is null || SelectedInstance is not { } game) return;
        var index = Servers.IndexOf(server);
        if (index < 0) return;
        try { await UpdateServerStatusAsync(server, index, game.Id, _detailSeq, true, _serverChecks.Token); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowToast($"刷新服务器失败，{ex.Message}", true); }
    }

    [RelayCommand]
    private async Task AddServerAsync()
    {
        if (SelectedInstance is not { } target || string.IsNullOrWhiteSpace(NewServerAddress))
        {
            ShowToast("请输入服务器地址", true);
            return;
        }
        try
        {
            var name = NewServerName;
            var address = NewServerAddress;
            await _content.AddServerAsync(target.Id, name, address, _lifetime.Token);
            if (target.Id != SelectedInstance?.Id || !IsServersTab) return;
            if (NewServerName == name && NewServerAddress == address) NewServerName = NewServerAddress = "";
            await LoadSelectedInstanceDetailsAsync();
            ShowToast("已添加服务器");
        }
        catch (Exception ex) { ShowToast($"添加服务器失败，{ex.Message}", true); }
    }

    [RelayCommand]
    private void DeleteServer(ServerEntry? server)
    {
        if (server is null || !Servers.Contains(server)) return;
        CancelEditServer();
        ServerToRemove = server;
    }

    [RelayCommand]
    private void CancelDeleteServer() => ServerToRemove = null;

    [RelayCommand]
    private async Task ConfirmDeleteServerAsync()
    {
        if (SelectedInstance is not { } target || ServerToRemove is not { } server) return;
        ServerToRemove = null;
        try
        {
            await _content.DeleteServerAsync(target.Id, server, _lifetime.Token);
            if (target.Id != SelectedInstance?.Id || !IsServersTab) return;
            await LoadSelectedInstanceDetailsAsync();
            ShowToast($"已移除服务器：{server.Name}");
        }
        catch (Exception ex) { ShowToast($"移除服务器失败，{ex.Message}", true); }
    }

    [RelayCommand]
    private void BeginEditServer(ServerEntry? server)
    {
        if (server is null || !Servers.Contains(server)) return;
        ServerToRemove = null;
        EditingServer = server;
        EditServerName = server.Name;
        EditServerAddress = server.Address;
    }

    [RelayCommand]
    private void CancelEditServer()
    {
        EditingServer = null;
        EditServerName = EditServerAddress = "";
    }

    [RelayCommand]
    private async Task SaveEditedServerAsync()
    {
        if (SelectedInstance is not { } target || EditingServer is not { } entry) return;
        if (string.IsNullOrWhiteSpace(EditServerAddress)) { ShowToast("请输入有效的服务器地址", true); return; }
        try
        {
            await _content.UpdateServerAsync(target.Id, entry, EditServerName, EditServerAddress, _lifetime.Token);
            if (target.Id != SelectedInstance?.Id || !IsServersTab) return;
            if (ReferenceEquals(entry, EditingServer)) CancelEditServer();
            await LoadSelectedInstanceDetailsAsync();
            ShowToast("服务器信息已更新");
        }
        catch (Exception ex) { ShowToast($"修改服务器失败，{ex.Message}", true); }
    }
}
