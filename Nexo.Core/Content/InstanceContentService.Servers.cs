using System.Collections.Immutable;
using System.Diagnostics;
using fNbt;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    private readonly SemaphoreSlim _serverFileGate = new(1, 1);

    private async Task<string> ServerFileAsync(Guid id, CancellationToken ct)
    {
        var instance = await RequireInstanceAsync(id, ct).ConfigureAwait(false);
        return DirectChild(instance.GameDirectory, Path.Combine(instance.GameDirectory, "servers.dat"), "服务器列表路径无效。");
    }

    private static string StoredAddress(string input)
    {
        var (host, port, explicitPort) = MinecraftServerAddressResolver.Parse(input);
        if (host.Contains(':')) host = $"[{host}]";
        return explicitPort ? $"{host}:{port}" : host;
    }

    private static string? ReadServerIcon(NbtCompound tag)
    {
        const string prefix = "data:image/png;base64,";
        if (tag["icon"] is NbtByteArray icon && icon.Value is { Length: > 0 and <= 65536 } data)
            return prefix + Convert.ToBase64String(data);
        if (tag["icon"] is not NbtString text || text.Value is not { Length: > 0 and <= 100000 } value) return null;
        return value.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? value : prefix + value;
    }

    public async Task<ImmutableArray<ServerEntry>> GetServersAsync(Guid instanceId, CancellationToken ct = default)
    {
        var path = await ServerFileAsync(instanceId, ct).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            if (!File.Exists(path)) return ImmutableArray<ServerEntry>.Empty;
            var nbt = new NbtFile();
            nbt.LoadFromFile(path);
            if (!nbt.RootTag.TryGet<NbtList>("servers", out var servers)) return [];
            var rows = ImmutableArray.CreateBuilder<ServerEntry>();
            for (var index = 0; index < servers!.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                if (servers[index] is not NbtCompound tag || tag["ip"] is not NbtString ip ||
                    string.IsNullOrWhiteSpace(ip.Value)) continue;
                var name = (tag["name"] as NbtString)?.Value ?? "Minecraft 服务器";
                rows.Add(new ServerEntry(name, ip.Value, false, FaviconDataUri: ReadServerIcon(tag)) { EntryIndex = index });
            }
            return rows.ToImmutable();
        }, ct).ConfigureAwait(false);
    }

    public Task AddServerAsync(Guid instanceId, string name, string address, CancellationToken ct = default) =>
        EditServerListAsync(instanceId, null, name, StoredAddress(address), ct);

    public Task UpdateServerAsync(Guid instanceId, string originalAddress, string newName, string newAddress, CancellationToken ct = default) =>
        UpdateServerAsync(instanceId, new ServerEntry("", originalAddress, false), newName, newAddress, ct);

    public Task UpdateServerAsync(Guid instanceId, ServerEntry entry, string name, string address, CancellationToken ct = default) =>
        EditServerListAsync(instanceId, entry, name, StoredAddress(address), ct);

    public Task DeleteServerAsync(Guid instanceId, string address, CancellationToken ct = default) =>
        DeleteServerAsync(instanceId, new ServerEntry("", address, false), ct);

    public Task DeleteServerAsync(Guid instanceId, ServerEntry entry, CancellationToken ct = default) =>
        EditServerListAsync(instanceId, entry, null, null, ct);

    private async Task EditServerListAsync(Guid instanceId, ServerEntry? original, string? name, string? address, CancellationToken ct)
    {
        var path = await ServerFileAsync(instanceId, ct).ConfigureAwait(false);
        await _serverFileGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var info = new FileInfo(path);
                var existed = info.Exists;
                var modified = info.LastWriteTimeUtc;
                var length = existed ? info.Length : 0;
                var nbt = new NbtFile();
                if (existed) nbt.LoadFromFile(path);
                else nbt.RootTag = new NbtCompound("");
                var compression = existed ? nbt.FileCompression : NbtCompression.None;
                if (!nbt.RootTag.TryGet<NbtList>("servers", out var list))
                {
                    if (nbt.RootTag.Contains("servers")) throw new InvalidDataException("服务器列表格式无效。");
                    list = new NbtList("servers", NbtTagType.Compound);
                    nbt.RootTag.Add(list);
                }
                if (list!.Count == 0) list.ListType = NbtTagType.Compound;
                NbtCompound target;
                if (original is null)
                {
                    target = new NbtCompound();
                    list.Add(target);
                }
                else
                {
                    bool Matches(NbtCompound row) => row["ip"] is NbtString ip &&
                        string.Equals(ip.Value, original.Address, StringComparison.OrdinalIgnoreCase);
                    if (original.EntryIndex >= 0)
                    {
                        if (original.EntryIndex >= list.Count || list[original.EntryIndex] is not NbtCompound row ||
                            !Matches(row) || ((row["name"] as NbtString)?.Value ?? "Minecraft 服务器") != original.Name)
                            throw new IOException("服务器列表已变化，请刷新后重试。");
                        target = row;
                    }
                    else
                    {
                        var matches = list.OfType<NbtCompound>().Where(Matches).Take(2).ToList();
                        if (matches.Count == 0) return;
                        if (matches.Count > 1) throw new IOException("同一地址有多条记录，请从列表选择要处理的服务器。");
                        target = matches[0];
                    }
                }
                if (address is null) list.Remove(target);
                else
                {
                    target["name"] = new NbtString("name", string.IsNullOrWhiteSpace(name) ? address : name.Trim());
                    target["ip"] = new NbtString("ip", address);
                }

                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        nbt.SaveToStream(stream, compression);
                        stream.Flush(true);
                    }
                    ct.ThrowIfCancellationRequested();
                    info.Refresh();
                    if (existed)
                    {
                        if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                            info.LastWriteTimeUtc != modified || info.Length != length)
                            throw new IOException("服务器列表已被外部程序修改，请刷新后重试。");
                        File.Replace(temp, path, null);
                    }
                    else File.Move(temp, path);
                }
                finally
                {
                    for (int attempt = 0; File.Exists(temp); attempt++)
                    {
                        try { File.Delete(temp); break; }
                        catch (IOException) when (attempt < 3) { Thread.Sleep(15 << attempt); }
                    }
                }
            }, ct).ConfigureAwait(false);
        }
        finally { _serverFileGate.Release(); }
    }

    public async Task<ServerEntry> PingServerAsync(ServerEntry server, CancellationToken ct = default)
    {
        using var totalBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        totalBudget.CancelAfter(TimeSpan.FromSeconds(10));
        ImmutableArray<MinecraftServerAddress> candidates;
        string virtualHost;
        try
        {
            virtualHost = MinecraftServerAddressResolver.Parse(server.Address).Host;
            candidates = await MinecraftServerAddressResolver.ResolveCandidatesAsync(server.Address, totalBudget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return OfflineServer(server, "离线 / 超时"); }
        catch (FormatException) { return OfflineServer(server, "地址格式无效"); }
        catch { return OfflineServer(server, "连接失败"); }

        foreach (var candidate in candidates.Take(4))
        {
            try
            {
                var result = await PingServerAtAsync(server, candidate.Host, candidate.Port, virtualHost, totalBudget.Token).ConfigureAwait(false);
                if (result.IsOnline) return result;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) when (totalBudget.IsCancellationRequested) { break; }
            catch { }
        }

        return OfflineServer(server, "离线 / 超时");
    }

    private static async Task<ServerEntry> PingServerAtAsync(ServerEntry server, string host, int port, string virtualHost, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            var result = await MinecraftStatusClient.ProbeStatusAsync(host, port, virtualHost, TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            if (result is null)
                return OfflineServer(server, $"{host}:{port} 离线 / 超时");

            var players = result.PlayersOnline is { } online && result.PlayersMaximum is { } maximum
                ? $"{online}/{maximum} 在线"
                : "在线";
            return server with
            {
                IsOnline = true,
                LatencyMs = result.RoundTripMs ?? (int)Math.Clamp(watch.ElapsedMilliseconds, 0, int.MaxValue),
                PlayersSummary = players,
                Version = result.Version,
                Description = result.Name,
                Motd = MinecraftMotd.Read(result.StatusDescription),
                PlayerSamples = result.PlayerSamples,
                FaviconDataUri = result.FaviconDataUri ?? server.FaviconDataUri
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            return OfflineServer(server, $"{host}:{port} 离线 / 超时");
        }
    }

    private static ServerEntry OfflineServer(ServerEntry server, string summary) => server with
    {
        IsOnline = false,
        LatencyMs = null,
        PlayersSummary = summary,
        Version = null,
        Description = null,
        Motd = [],
        PlayerSamples = []
    };
}
