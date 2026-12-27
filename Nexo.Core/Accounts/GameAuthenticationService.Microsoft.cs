using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Nexo.Core.Contracts.Accounts;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Accounts;

public sealed partial class GameAuthenticationService
{
    private readonly Func<TimeSpan, CancellationToken, Task> _waitForPoll = Task.Delay;

    internal GameAuthenticationService(HttpClient http, Func<TimeSpan, CancellationToken, Task> waitForPoll)
        : this(http) => _waitForPoll = waitForPoll;

    // The normal download client follows redirects and has a ten-minute timeout.
    // Use the same proxy, but keep each account exchange on the requested endpoint.
    private async Task<HttpResponseMessage> SendAccountAsync(HttpRequestMessage request, CancellationToken ct)
    {
        request.Options.Set(SettingsAwareHttpMessageHandler.NoRedirect, true);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if ((int)response.StatusCode is < 300 or >= 400) return response;
            response.Dispose();
            throw new InvalidOperationException("登录服务返回了重定向，请检查网络和代理设置。");
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException("连接微软登录服务超时，请重试。", ex, HttpStatusCode.RequestTimeout);
        }
    }

    private async Task<HttpResponseMessage> PostAccountAsync(string endpoint, HttpContent content, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = content };
        return await SendAccountAsync(request, ct).ConfigureAwait(false);
    }

    private static string RequiredString(JsonElement obj, string name, string message) =>
        ReadString(obj, name) is { } value && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException(message);

    private static int PositiveSeconds(JsonElement obj, string name, int fallback)
    {
        if (!obj.TryGetProperty(name, out var value)) return fallback;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var seconds) && seconds > 0) return seconds;
        throw new InvalidOperationException("登录服务返回的有效期或轮询间隔无效，请重试。");
    }

    public static bool IsMicrosoftVerificationUri(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps &&
        url.IsDefaultPort && url.UserInfo.Length == 0 && url.IdnHost is
            "microsoft.com" or "www.microsoft.com" or "login.microsoftonline.com" or "login.live.com" or "microsoftonline.com";

    private async Task<(string AccessToken, string? RefreshToken)> AuthorizeDeviceAsync(
        string clientId, Action<DeviceCodePrompt>? onDeviceCode, CancellationToken ct)
    {
        using var request = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["scope"] = "XboxLive.signin offline_access"
        });
        using var response = await PostAccountAsync(DeviceCodeEndpoint, request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"无法向微软发起设备码登录（HTTP {(int)response.StatusCode}），请检查网络连接后重试。");
        using var device = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var root = device.RootElement;
        var deviceCode = RequiredString(root, "device_code", "微软返回无效设备码。");
        var userCode = RequiredString(root, "user_code", "微软未返回登录代码。");
        var completeUri = ReadString(root, "verification_uri_complete");
        var autoFill = IsMicrosoftVerificationUri(completeUri);
        var verifyUri = autoFill ? completeUri : ReadString(root, "verification_uri");
        if (!IsMicrosoftVerificationUri(verifyUri)) throw new InvalidOperationException("微软登录验证地址无效。");
        var expiresIn = Math.Min(PositiveSeconds(root, "expires_in", 900), 86400);
        var interval = TimeSpan.FromSeconds(Math.Min(expiresIn, PositiveSeconds(root, "interval", 5)));

        using var expiry = CancellationTokenSource.CreateLinkedTokenSource(ct);
        expiry.CancelAfter(TimeSpan.FromSeconds(expiresIn));
        ct.ThrowIfCancellationRequested();
        onDeviceCode?.Invoke(new DeviceCodePrompt(userCode, verifyUri!,
            autoFill ? "验证页会自动填写代码，请在浏览器中确认登录。" : "请在微软验证页输入上方代码，授权完成后将自动登录。",
            expiresIn));
        try
        {
            return await PollDeviceAsync(clientId, deviceCode, interval, expiry.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && expiry.IsCancellationRequested)
        {
            throw new TimeoutException("微软登录验证码已过期，请重新登录。");
        }
    }

    private async Task<(string, string?)> PollDeviceAsync(string clientId, string deviceCode,
        TimeSpan interval, CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(2);
        var retries = 0;
        while (true)
        {
            await _waitForPoll(delay, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            try
            {
                using var request = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                    ["client_id"] = clientId,
                    ["device_code"] = deviceCode
                });
                using var response = await PostAccountAsync(TokenEndpoint, request, ct).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.RequestTimeout || (int)response.StatusCode >= 500)
                    throw new HttpRequestException("微软登录服务暂不可用。", null, response.StatusCode);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    interval += TimeSpan.FromSeconds(5);
                    delay = response.Headers.RetryAfter?.Delta is { } after && after > interval ? after : interval;
                    continue;
                }
                using var poll = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                ct.ThrowIfCancellationRequested();
                var root = poll.RootElement;
                if (response.IsSuccessStatusCode && ReadString(root, "error") is null)
                    return (RequiredString(root, "access_token", "微软未返回有效的访问令牌。"), ReadString(root, "refresh_token"));

                switch (ReadString(root, "error"))
                {
                    case "authorization_pending": break;
                    case "slow_down": interval += TimeSpan.FromSeconds(5); break;
                    case "expired_token": throw new TimeoutException("微软登录验证码已过期，请重新登录。");
                    case "access_denied":
                    case "authorization_declined": throw new OperationCanceledException("已取消微软正版登录授权。");
                    default: throw new InvalidOperationException("微软设备授权失败，请重新登录。");
                }
                retries = 0;
                delay = interval;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                ex is HttpRequestException or JsonException)
            {
                if (++retries > 3) throw new InvalidOperationException("多次连接微软登录服务失败，请检查网络后重试。", ex);
                delay = TimeSpan.FromSeconds(2);
            }
        }
    }

    private static InvalidOperationException XboxError(HttpStatusCode status, string body)
    {
        string? code = null;
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("XErr", out var error))
                code = error.ToString();
        }
        catch (JsonException) { }
        return code switch
        {
            "2148916227" => new InvalidOperationException("该账户已被 Xbox Live 封禁。"),
            "2148916233" => new MicrosoftAccountException(MicrosoftAccountAction.SetUpXbox,
                "该账户尚未创建 Xbox 档案，请先在 Xbox 官网登录并完成设置。"),
            "2148916235" => new InvalidOperationException("该账户所在国家或地区暂不支持 Xbox Live 服务。"),
            "2148916236" or "2148916237" => new MicrosoftAccountException(MicrosoftAccountAction.CheckFamilySettings,
                "请在微软账户中完成年龄验证后再登录。"),
            "2148916238" => new MicrosoftAccountException(MicrosoftAccountAction.CheckFamilySettings,
                "请监护人在微软家庭设置中确认该账户的年龄和 Xbox 权限。"),
            _ => new InvalidOperationException($"XSTS 授权失败（HTTP {(int)status}）。")
        };
    }

    private async Task<(string McToken, DateTimeOffset ExpiresAt, PlayerProfile Profile)>
        CompleteMinecraftAuthChainAsync(string msaAccessToken, CancellationToken ct)
    {
        // 1. Xbox Live (XBL)
        var xblPayload = JsonSerializer.Serialize(new
        {
            Properties = new
            {
                AuthMethod = "RPS",
                SiteName = "user.auth.xboxlive.com",
                RpsTicket = "d=" + msaAccessToken
            },
            RelyingParty = "http://auth.xboxlive.com",
            TokenType = "JWT"
        });
        using var xblResp = await PostAccountAsync(XblAuthEndpoint, new StringContent(xblPayload, Encoding.UTF8, "application/json"), ct).ConfigureAwait(false);
        if (!xblResp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Xbox Live 验证失败（HTTP {(int)xblResp.StatusCode}）。");
        using var xblDoc = JsonDocument.Parse(await xblResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var xblToken = RequiredString(xblDoc.RootElement, "Token", "Xbox Live 未返回有效的登录信息。");

        // 2. XSTS
        var xstsPayload = JsonSerializer.Serialize(new
        {
            Properties = new
            {
                SandboxId = "RETAIL",
                UserTokens = new[] { xblToken }
            },
            RelyingParty = "rp://api.minecraftservices.com/",
            TokenType = "JWT"
        });
        using var xstsResp = await PostAccountAsync(XstsAuthEndpoint, new StringContent(xstsPayload, Encoding.UTF8, "application/json"), ct).ConfigureAwait(false);
        var xstsBody = await xstsResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!xstsResp.IsSuccessStatusCode) throw XboxError(xstsResp.StatusCode, xstsBody);
        using var xstsDoc = JsonDocument.Parse(xstsBody);
        var xstsToken = RequiredString(xstsDoc.RootElement, "Token", "XSTS 未返回有效的登录信息。");
        if (!xstsDoc.RootElement.TryGetProperty("DisplayClaims", out var claims) ||
            claims.ValueKind != JsonValueKind.Object || !claims.TryGetProperty("xui", out var users) ||
            users.ValueKind != JsonValueKind.Array || users.GetArrayLength() == 0)
            throw new InvalidOperationException("XSTS 未返回有效的 Xbox 用户标识。");
        var userHash = RequiredString(users[0], "uhs", "XSTS 未返回有效的 Xbox 用户标识。");

        // 3. Minecraft Services Login
        var mcPayload = JsonSerializer.Serialize(new { identityToken = $"XBL3.0 x={userHash};{xstsToken}" });
        using var mcResp = await PostAccountAsync(McLoginEndpoint, new StringContent(mcPayload, Encoding.UTF8, "application/json"), ct).ConfigureAwait(false);
        if (!mcResp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Minecraft 服务登录失败（HTTP {(int)mcResp.StatusCode}）。");
        using var mcDoc = JsonDocument.Parse(await mcResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var mcToken = RequiredString(mcDoc.RootElement, "access_token", "Minecraft 服务未返回有效的访问令牌。");
        var mcExp = PositiveSeconds(mcDoc.RootElement, "expires_in", 86400);
        var expiresAt = DateTimeOffset.UtcNow.AddSeconds(mcExp);

        var profile = await VerifyMinecraftProfileAsync(mcToken, ct).ConfigureAwait(false)
            ?? throw SignInRequired();
        return (mcToken, expiresAt, profile);
    }

    // Only an expired bearer token can be renewed. Missing ownership, malformed replies
    // and server errors must not start the game using the local account file.
    private sealed record PlayerProfile(string Uuid, string Name, MinecraftCosmeticProfile Cosmetics)
    {
        public string? SkinUrl => Cosmetics.SkinUrl;
    }

    private static PlayerProfile ReadPlayerProfile(JsonElement profile)
    {
        if (!Guid.TryParse(ReadString(profile, "id"), out var playerId) || playerId == Guid.Empty)
            throw new InvalidOperationException("Minecraft 服务返回的玩家标识无效。");
        var name = RequiredString(profile, "name", "Minecraft 服务未返回玩家名称。");
        return new(playerId.ToString("D"), name, ReadCosmetics(profile));
    }

    private async Task<PlayerProfile?> VerifyMinecraftProfileAsync(
        string mcToken, CancellationToken ct)
    {
        using var licenseRequest = new HttpRequestMessage(HttpMethod.Get, "https://api.minecraftservices.com/entitlements/mcstore");
        licenseRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", mcToken);
        using var licenseResponse = await SendAccountAsync(licenseRequest, ct).ConfigureAwait(false);
        if (licenseResponse.StatusCode == HttpStatusCode.Unauthorized) return null;
        if (!licenseResponse.IsSuccessStatusCode)
            throw new InvalidOperationException($"检查 Minecraft 游戏许可失败（HTTP {(int)licenseResponse.StatusCode}），请稍后重试。");
        using var license = JsonDocument.Parse(await licenseResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (!license.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Minecraft 游戏许可信息不完整，请稍后重试。");
        if (!items.EnumerateArray().Any(item => ReadString(item, "name") is "product_minecraft" or "game_minecraft"))
            throw new MicrosoftAccountException(MicrosoftAccountAction.GetMinecraft, "该微软账户没有有效的 Minecraft Java 版游戏许可。");

        using var profReq = new HttpRequestMessage(HttpMethod.Get, McProfileEndpoint);
        profReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", mcToken);
        using var profResp = await SendAccountAsync(profReq, ct).ConfigureAwait(false);
        if (profResp.StatusCode == HttpStatusCode.Unauthorized) return null;
        if (profResp.StatusCode == HttpStatusCode.NotFound)
            throw new MicrosoftAccountException(MicrosoftAccountAction.CreatePlayer, "此账户已拥有游戏，请先在 Minecraft 官网创建 Java 版玩家档案。");
        if (!profResp.IsSuccessStatusCode)
            throw new InvalidOperationException($"读取 Minecraft 玩家档案失败（HTTP {(int)profResp.StatusCode}），请稍后重试。");
        using var profDoc = JsonDocument.Parse(await profResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        return ReadPlayerProfile(profDoc.RootElement);
    }
}
