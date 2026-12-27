using System.Diagnostics;
using System.Net.Http;
using Nexo.Core.Contracts.Launcher;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Download;

namespace Nexo.Core.Minecraft;

/// <summary>
/// Routes resource downloads and catalog requests through the currently selected proxy policy.
/// Handler pools keep connection reuse while allowing settings changes to take effect
/// without restarting the application.
/// </summary>
internal sealed class SettingsAwareHttpMessageHandler : HttpMessageHandler
{
    private const int MaxRetainedHandlers = 8;
    internal static readonly HttpRequestOptionsKey<bool> NoRedirect = new("Nexo.NoRedirect");
    private readonly IGlobalSettingsService _settings;
    private readonly IDiagnosticsService? _diagnostics;
    private readonly Func<NetworkSettings, HttpMessageHandler> _handlerFactory;
    private readonly object _sync = new();
    private readonly Dictionary<NetworkKey, HandlerEntry> _handlers = [];
    private long _lastUsed;

    public SettingsAwareHttpMessageHandler(
        IGlobalSettingsService settings,
        Func<NetworkSettings, HttpMessageHandler>? handlerFactory = null,
        IDiagnosticsService? diagnostics = null)
    {
        _settings = settings;
        _diagnostics = diagnostics;
        _handlerFactory = handlerFactory ?? (network => MinecraftLauncherFactory.CreateHandler(network));
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var settings = await _settings.GetAsync(cancellationToken).ConfigureAwait(false);
        var key = NetworkKey.From(settings.Network, request.Options.TryGetValue(NoRedirect, out var direct) && direct);
        HandlerEntry entry;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_handlers.TryGetValue(key, out entry!))
            {
                var handler = _handlerFactory(settings.Network);
                if (key.NoRedirect && handler is SocketsHttpHandler sockets) sockets.AllowAutoRedirect = false;
                entry = new HandlerEntry(new HttpMessageInvoker(handler, disposeHandler: true));
                _handlers.Add(key, entry);
            }
            entry.InFlight++;
            entry.LastUsed = ++_lastUsed;
            PruneHandlersUnlocked();
        }

        var log = settings.Network.EnableDebugLogging ? _diagnostics : null;
        var started = log is null ? 0 : Stopwatch.GetTimestamp();
        string? result = null;
        try
        {
            HttpResponseMessage response;
            if (DownloadNetworkPolicy.CommunityMirror(request) is { } mirror)
            {
                DownloadNetworkPolicy.ApplyHttpVersion(request, settings.Download.HttpMode, smallOrBatch: true);
                response = await DownloadNetworkPolicy.SendCommunityAsync(entry.Invoker, request, mirror,
                    DownloadNetworkPolicy.CommunityMode(settings.Download), cancellationToken).ConfigureAwait(false);
            }
            else response = await entry.Invoker.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (log is not null) result = $"HTTP/{response.Version} {(int)response.StatusCode}";
            return response;
        }
        catch (Exception ex) when (log is not null)
        {
            result = cancellationToken.IsCancellationRequested ? "已取消" : ex.GetType().Name;
            throw;
        }
        finally
        {
            // URLs, error messages, headers and request bodies may contain login
            // details, private server names or signed download links.
            log?.Record("DEBUG", "HTTP", $"{settings.Network.ProxyMode} {result} ({Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms)");
            lock (_sync)
            {
                entry.InFlight--;
                entry.LastUsed = ++_lastUsed;
                PruneHandlersUnlocked();
            }
        }
    }

    private bool _disposed;

    private void PruneHandlersUnlocked()
    {
        while (_handlers.Count > MaxRetainedHandlers)
        {
            var oldest = _handlers
                .Where(pair => pair.Value.InFlight == 0)
                .MinBy(pair => pair.Value.LastUsed);
            if (oldest.Value is null) return;
            _handlers.Remove(oldest.Key);
            oldest.Value.Invoker.Dispose();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                foreach (var entry in _handlers.Values) entry.Invoker.Dispose();
                _handlers.Clear();
            }
        }
        base.Dispose(disposing);
    }

    private sealed class HandlerEntry(HttpMessageInvoker invoker)
    {
        public HttpMessageInvoker Invoker { get; } = invoker;
        public int InFlight { get; set; }
        public long LastUsed { get; set; }
    }

    private readonly record struct NetworkKey(ProxyMode Mode, string? Address, string? User, string? Password, bool EnableDoH, DownloadNodePin[]? Nodes, bool NoRedirect)
    {
        public static NetworkKey From(NetworkSettings settings, bool noRedirect) => new(
            settings.ProxyMode,
            settings.ProxyMode == ProxyMode.Custom ? settings.ProxyAddress?.Trim() : null,
            settings.ProxyMode == ProxyMode.Custom ? settings.ProxyUsername?.Trim() : null,
            settings.ProxyMode == ProxyMode.Custom ? settings.ProxyPassword : null,
            settings.EnableDoH, settings.UseDownloadNodes ? settings.DownloadNodes : null, noRedirect);
    }
}
