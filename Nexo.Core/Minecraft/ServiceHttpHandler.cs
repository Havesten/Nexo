using System.Net;

namespace Nexo.Core.Minecraft;

// Service traffic never inherits the OS proxy, resource proxy, DNS pins or mirror rewriting.
internal sealed class ServiceHttpHandler : HttpMessageHandler
{
    internal static SocketsHttpHandler Create(bool redirect) => new()
    {
        UseProxy = false, UseCookies = false, AllowAutoRedirect = redirect,
        AutomaticDecompression = DecompressionMethods.All, ConnectTimeout = TimeSpan.FromSeconds(12),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };
    private readonly HttpMessageInvoker _direct = new(Create(false));
    private readonly HttpMessageInvoker _follow = new(Create(true));
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var noRedirect = request.Options.TryGetValue(SettingsAwareHttpMessageHandler.NoRedirect, out var flag) && flag
            || request.Method != HttpMethod.Get || request.Headers.Authorization != null;
        return (noRedirect ? _direct : _follow).SendAsync(request, ct);
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) { _direct.Dispose(); _follow.Dispose(); }
        base.Dispose(disposing);
    }
}
