using System.Net;
using System.Text.Json;
using Nexo.Core.Accounts;
using Nexo.Core.Contracts.Accounts;
using Nexo.Core.Minecraft;
using Nexo.Core.Storage;
using Xunit;

namespace Nexo.Tests;

public sealed partial class NexoCoreTests
{
    private sealed class MicrosoftStub : HttpMessageHandler
    {
        public string PlayerId { get; set; } = Guid.NewGuid().ToString("N");
        public string Player { get; set; } = "Example";
        public string Entitlement { get; set; } = "game_minecraft";
        public bool IncludeUserHash { get; set; } = true;
        public long? XboxError { get; set; }
        public Func<CancellationToken, Task>? OnProfile { get; set; }
        public int ProfileCode { get; set; } = 200;
        public int LicenseCode { get; set; } = 200;
        public bool RejectCachedOnce { get; set; }
        public bool RejectProfileOnce { get; set; }
        public bool RejectRefresh { get; set; }
        public int Lifetime { get; set; } = 3600;
        public string Website { get; set; } = "https://www.microsoft.com/link";
        public string? Complete { get; set; }
        public List<string> Requests { get; } = [];
        public List<int> Delays { get; } = [];
        public Queue<string> Poll { get; } = new();

        public Task WaitAsync(TimeSpan delay, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Delays.Add((int)delay.TotalSeconds);
            return Task.CompletedTask;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!;
            Assert.Equal("https", url.Scheme);
            Assert.True(request.Options.TryGetValue(SettingsAwareHttpMessageHandler.NoRedirect, out var direct) && direct);
            Requests.Add(url.AbsolutePath);
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            static HttpResponseMessage Reply(object data, int code = 200) =>
                new((HttpStatusCode)code) { Content = new StringContent(JsonSerializer.Serialize(data)) };
            if (url.AbsolutePath is "/entitlements/mcstore" or "/minecraft/profile")
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("Bearer example-game-token", request.Headers.Authorization?.ToString());
            }
            else
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Null(request.Headers.Authorization);
            }
            switch (url.Host + url.AbsolutePath)
            {
                case "login.microsoftonline.com/consumers/oauth2/v2.0/devicecode":
                    Assert.Contains("XboxLive.signin+offline_access", body);
                    return Reply(new { user_code = "EXAMPLE", device_code = "example-poll", expires_in = 120, interval = 6,
                        verification_uri = Website, verification_uri_complete = Complete });
                case "login.microsoftonline.com/consumers/oauth2/v2.0/token":
                    if (body.Contains("grant_type=refresh_token"))
                    {
                        Assert.Contains("refresh_token=example-refresh", body);
                        if (RejectRefresh) return Reply(new { error = "invalid_grant" }, 400);
                        return Reply(new { access_token = "example-login" });
                    }
                    Assert.Contains("device_code=example-poll", body);
                    if (Poll.TryDequeue(out var result))
                    {
                        if (result == "disconnect") throw new HttpRequestException("Temporary error");
                        if (result == "unavailable") return Reply(new { }, 503);
                        if (result == "limited") return Reply(new { }, 429);
                        return Reply(new { error = result }, 400);
                    }
                    return Reply(new { access_token = "example-login", refresh_token = "example-refresh" });
                case "user.auth.xboxlive.com/user/authenticate":
                    Assert.Contains("d=example-login", body);
                    return Reply(new { Token = "example-xbl", DisplayClaims = new { xui = new[] { new { uhs = "old" } } } });
                case "xsts.auth.xboxlive.com/xsts/authorize":
                    Assert.Contains("example-xbl", body);
                    if (XboxError.HasValue) return Reply(new { XErr = XboxError.Value }, 401);
                    return IncludeUserHash ? Reply(new { Token = "example-xsts", DisplayClaims = new { xui = new[] { new { uhs = "current" } } } })
                        : Reply(new { Token = "example-xsts" });
                case "api.minecraftservices.com/authentication/login_with_xbox":
                    using (var json = JsonDocument.Parse(body))
                        Assert.Equal("XBL3.0 x=current;example-xsts", json.RootElement.GetProperty("identityToken").GetString());
                    return Reply(new { access_token = "example-game-token", expires_in = Lifetime });
                case "api.minecraftservices.com/entitlements/mcstore":
                    if (RejectCachedOnce)
                    {
                        RejectCachedOnce = false;
                        return Reply(new { }, 401);
                    }
                    return Reply(new { items = new[] { new { name = Entitlement } } }, LicenseCode);
                case "api.minecraftservices.com/minecraft/profile":
                    if (OnProfile is { } action)
                    {
                        OnProfile = null;
                        await action(ct);
                    }
                    if (RejectProfileOnce)
                    {
                        RejectProfileOnce = false;
                        return Reply(new { }, 401);
                    }
                    return Reply(new { id = PlayerId, name = Player, skins = new[]
                    {
                        new { state = "INACTIVE", url = "https://textures.minecraft.net/old" },
                        new { state = "ACTIVE", url = "https://textures.minecraft.net/new" }
                    } }, ProfileCode);
                default: throw new InvalidOperationException("Unexpected API request");
            }
        }
    }

    [Fact]
    public async Task OpenEditionRequiresMicrosoftClientIdBeforeRequestingDeviceCode()
    {
        using var stub = new MicrosoftStub();
        using var http = new HttpClient(stub);
        var service = new GameAuthenticationService(http, stub.WaitAsync);
        var previous = Environment.GetEnvironmentVariable("NEXO_MS_CLIENT_ID");
        try
        {
            Environment.SetEnvironmentVariable("NEXO_MS_CLIENT_ID", null);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.LoginMicrosoftAsync());
            Assert.Contains("NEXO_MS_CLIENT_ID", error.Message);
            Assert.Empty(stub.Requests);
        }
        finally { Environment.SetEnvironmentVariable("NEXO_MS_CLIENT_ID", previous); }
    }

    [Theory]
    [InlineData("product_minecraft")]
    [InlineData("game_minecraft")]
    public async Task MicrosoftInteractiveLoginUsesCurrentClaimsAndChecksOwnershipBeforeSaving(string entitlement)
    {
        using var stub = new MicrosoftStub { Entitlement = entitlement, Complete = "https://login.live.com/complete" };
        using var http = new HttpClient(stub);
        var service = new GameAuthenticationService(http, stub.WaitAsync);
        stub.Poll.Enqueue("authorization_pending");
        stub.Poll.Enqueue("slow_down");
        stub.Poll.Enqueue("disconnect");
        stub.Poll.Enqueue("unavailable");
        stub.Poll.Enqueue("limited");
        DeviceCodePrompt? prompt = null;
        var account = await service.LoginMicrosoftAsync(value => prompt = value);
        Assert.Equal("EXAMPLE", prompt!.UserCode);
        Assert.Equal(stub.Complete, prompt.VerificationUri);
        Assert.DoesNotContain("example-poll", prompt.Message);
        Assert.Equal([2, 6, 11, 2, 2, 16], stub.Delays);
        Assert.Equal(["/entitlements/mcstore", "/minecraft/profile"], stub.Requests.TakeLast(2));
        Assert.Equal(Guid.Parse(stub.PlayerId).ToString("D"), account.Uuid);
        Assert.Equal("https://textures.minecraft.net/new", account.SkinUrl);
        var saved = await LauncherStore.ReadAsync(NexoPaths.AccountsFile);
        Assert.DoesNotContain("example-game-token", saved);
        Assert.DoesNotContain("example-refresh", saved);
        Assert.DoesNotContain("example-poll", saved);
        var next = await service.LoginMicrosoftAsync();
        Assert.Equal(account.Id, next.Id);
        Assert.Equal(next, Assert.Single(await new GameAuthenticationService(http).GetAccountsAsync(), x => x.IsSelected));
    }

    [Theory]
    [InlineData("unowned", "没有有效")]
    [InlineData("missingProfile", "创建")]
    [InlineData("redirect", "重定向")]
    [InlineData("banned", "封禁")]
    [InlineData("badId", "标识")]
    [InlineData("profileUnavailable", "503")]
    [InlineData("licenseUnavailable", "503")]
    [InlineData("noUserHash", "XSTS")]
    [InlineData("badLink", "地址")]
    [InlineData("network", "网络")]
    public async Task MicrosoftFailuresKeepExistingAccountAndFile(string reason, string message)
    {
        using var stub = new MicrosoftStub();
        using var http = new HttpClient(stub);
        var service = new GameAuthenticationService(http, stub.WaitAsync);
        var previous = await service.LoginMicrosoftAsync();
        stub.Requests.Clear();
        var before = await LauncherStore.ReadAsync(NexoPaths.AccountsFile);
        switch (reason)
        {
            case "unowned": stub.Entitlement = "game_other"; break;
            case "missingProfile": stub.ProfileCode = 404; break;
            case "redirect": stub.LicenseCode = 307; break;
            case "banned": stub.XboxError = 2148916227; break;
            case "badId": stub.PlayerId = "bad-id"; break;
            case "profileUnavailable": stub.ProfileCode = 503; break;
            case "licenseUnavailable": stub.LicenseCode = 503; break;
            case "noUserHash": stub.IncludeUserHash = false; break;
            case "badLink": stub.Website = "https://www.microsoft.com.example.com/link"; break;
            case "network": for (var i = 0; i < 4; i++) stub.Poll.Enqueue("disconnect"); break;
        }
        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => service.LoginMicrosoftAsync());
        if (reason == "unowned") Assert.Equal(MicrosoftAccountAction.GetMinecraft, Assert.IsType<MicrosoftAccountException>(error).Action);
        if (reason == "missingProfile") Assert.Equal(MicrosoftAccountAction.CreatePlayer, Assert.IsType<MicrosoftAccountException>(error).Action);
        Assert.Contains(message, error.Message);
        if (reason is "unowned" or "licenseUnavailable" or "noUserHash")
            Assert.DoesNotContain("/minecraft/profile", stub.Requests);
        Assert.Equal(before, await LauncherStore.ReadAsync(NexoPaths.AccountsFile));
        Assert.Equal(previous, Assert.Single(await service.GetAccountsAsync(), x => x.IsSelected));
    }

    [Theory]
    [InlineData("access_denied")]
    [InlineData("authorization_declined")]
    [InlineData("expired_token")]
    [InlineData("cancel")]
    public async Task MicrosoftAuthorizationCanEndBeforeClaimExchange(string result)
    {
        using var stub = new MicrosoftStub();
        using var http = new HttpClient(stub);
        using var cancelled = new CancellationTokenSource();
        var service = new GameAuthenticationService(http, stub.WaitAsync);
        stub.Poll.Enqueue(result);
        var task = service.LoginMicrosoftAsync(_ => { if (result == "cancel") cancelled.Cancel(); }, cancelled.Token);
        if (result == "expired_token") await Assert.ThrowsAsync<TimeoutException>(() => task);
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(result == "cancel" ? 1 : 2, stub.Requests.Count);
        Assert.False(LauncherStore.Exists(NexoPaths.AccountsFile));
    }

    [Fact]
    public async Task MicrosoftLaunchGetsRenewedNameAndUsesSameAccountAcrossConcurrentRefreshes()
    {
        using var stub = new MicrosoftStub { Lifetime = 20 };
        using var http = new HttpClient(stub);
        var auth = new GameAuthenticationService(http, stub.WaitAsync);
        var account = await auth.LoginMicrosoftAsync();
        var originalProfile = stub.PlayerId;
        stub.PlayerId = Guid.NewGuid().ToString("N");
        var other = await auth.LoginMicrosoftAsync();
        stub.PlayerId = originalProfile;
        stub.Player = "Updated";
        stub.Lifetime = 120;
        stub.Requests.Clear();
        var launches = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => InstanceService.ResolveLaunchSessionAsync(auth, account, default)));
        Assert.All(launches, current =>
        {
            Assert.Equal("Updated", current.Account.Username);
            Assert.Equal("Updated", current.Session.Username);
            Assert.Equal(stub.PlayerId, current.Session.UUID);
            Assert.Equal("msa", current.Session.UserType);
        });
        Assert.Single(stub.Requests, path => path.EndsWith("/token", StringComparison.Ordinal));
        Assert.Equal(other, Assert.Single(await auth.GetAccountsAsync(), x => x.IsSelected));
    }

    [Theory]
    [InlineData("unowned", "没有有效")]
    [InlineData("identity", "不符")]
    [InlineData("noProfile", "创建")]
    [InlineData("unavailable", "503")]
    public async Task MicrosoftCachedLaunchRequiresValidOwnershipAndSamePlayer(string error, string reason)
    {
        using var stub = new MicrosoftStub();
        using var http = new HttpClient(stub);
        var auth = new GameAuthenticationService(http, stub.WaitAsync);
        var player = await auth.LoginMicrosoftAsync();
        var saved = await LauncherStore.ReadAsync(NexoPaths.AccountsFile);
        stub.Requests.Clear();
        switch (error)
        {
            case "unowned": stub.Entitlement = "unrelated"; break;
            case "identity": stub.PlayerId = Guid.NewGuid().ToString("N"); break;
            case "noProfile": stub.ProfileCode = 404; break;
            case "unavailable": stub.LicenseCode = 503; break;
        }
        var failure = await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            InstanceService.ResolveLaunchSessionAsync(auth, player, default));
        Assert.Contains(reason, failure.Message);
        Assert.Equal("/entitlements/mcstore", stub.Requests[0]);
        Assert.DoesNotContain(stub.Requests, path => path.EndsWith("/token", StringComparison.Ordinal));
        Assert.Equal(saved, await LauncherStore.ReadAsync(NexoPaths.AccountsFile));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MicrosoftCachedLaunchRefreshesRejectedTokenOnceAndUsesCurrentName(bool revoked)
    {
        using var stub = new MicrosoftStub();
        using var http = new HttpClient(stub);
        var auth = new GameAuthenticationService(http, stub.WaitAsync);
        var player = await auth.LoginMicrosoftAsync();
        stub.Requests.Clear();
        stub.RejectCachedOnce = revoked;
        stub.Player = "UpdatedName";
        var verified = await InstanceService.ResolveLaunchSessionAsync(auth, player, default);
        Assert.Equal("UpdatedName", verified.Session.Username);
        Assert.Equal("UpdatedName", Assert.Single(await new GameAuthenticationService(http).GetAccountsAsync()).Username);
        Assert.Equal(revoked ? 1 : 0, stub.Requests.Count(path => path.EndsWith("/token", StringComparison.Ordinal)));
        Assert.Equal(revoked ? 2 : 1, stub.Requests.Count(path => path == "/entitlements/mcstore"));
        Assert.Equal("/minecraft/profile", stub.Requests[^1]);
    }

    [Theory]
    [InlineData(2148916233L, MicrosoftAccountAction.SetUpXbox)]
    [InlineData(2148916238L, MicrosoftAccountAction.CheckFamilySettings)]
    [InlineData(2148916236L, MicrosoftAccountAction.CheckFamilySettings)]
    public async Task MicrosoftLoginProvidesXboxGuidanceWithoutSavingAccount(long code, MicrosoftAccountAction action)
    {
        using var stub = new MicrosoftStub { XboxError = code };
        using var http = new HttpClient(stub);
        var auth = new GameAuthenticationService(http, stub.WaitAsync);
        var error = await Assert.ThrowsAsync<MicrosoftAccountException>(() => auth.LoginMicrosoftAsync());
        Assert.Equal(action, error.Action);
        Assert.Empty(await auth.GetAccountsAsync());
        Assert.Equal("/xsts/authorize", stub.Requests[^1]);
    }

    [Theory]
    [InlineData(3600, true)]
    [InlineData(3600, false)]
    [InlineData(5, true)]
    [InlineData(5, false)]
    public async Task MicrosoftLaunchStopsWhenLoginIsReplacedOrRemovedDuringVerification(int lifetime, bool remove)
    {
        using var stub = new MicrosoftStub { Lifetime = lifetime };
        using var http = new HttpClient(stub);
        var auth = new GameAuthenticationService(http, stub.WaitAsync);
        var player = await auth.LoginMicrosoftAsync();
        stub.OnProfile = async _ =>
        {
            if (remove) await auth.RemoveAccountAsync(player.Id);
            else
            {
                stub.Player = "NewLogin";
                await auth.LoginMicrosoftAsync();
            }
        };
        var error = await Record.ExceptionAsync(() => InstanceService.ResolveLaunchSessionAsync(auth, player, default));
        Assert.True(error is InvalidOperationException or KeyNotFoundException, error?.Message);
        var profiles = await new GameAuthenticationService(http).GetAccountsAsync();
        if (remove) Assert.Empty(profiles);
        else Assert.Equal("NewLogin", Assert.Single(profiles).Username);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("files")]
    [InlineData("account")]
    [InlineData("cancel")]
    [InlineData("removed")]
    public async Task MicrosoftLaunchChecksRunTogetherCancelAndDrainBothBranches(string mode)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        using var stub = new MicrosoftStub();
        using var http = new HttpClient(stub);
        var auth = new GameAuthenticationService(http, stub.WaitAsync);
        var player = await auth.LoginMicrosoftAsync();
        var loginStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loginStopped = false;
        var scanStopped = false;
        stub.OnProfile = async ct =>
        {
            try
            {
                loginStarted.SetResult();
                await scanStarted.Task.WaitAsync(ct);
                if (mode == "account") stub.ProfileCode = 404;
                if (mode is "files" or "cancel") await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            finally { loginStopped = true; }
        };
        async Task<int> CheckFiles(CancellationToken ct)
        {
            try
            {
                scanStarted.SetResult();
                await loginStarted.Task.WaitAsync(ct);
                if (mode == "files") throw new IOException("missing file");
                if (mode == "cancel") await preparation.CancelAsync();
                if (mode is "account" or "cancel") await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                if (mode == "removed") await auth.RemoveAccountAsync(player.Id, ct);
                return 42;
            }
            finally { scanStopped = true; }
        }
        var job = InstanceService.PrepareLaunchAsync(auth, player, CheckFiles, preparation);
        if (mode == "files") await Assert.ThrowsAsync<IOException>(() => job);
        else if (mode == "account") await Assert.ThrowsAsync<MicrosoftAccountException>(() => job);
        else if (mode == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job);
        else if (mode == "removed") await Assert.ThrowsAsync<InvalidOperationException>(() => job);
        else
        {
            var ready = await job;
            Assert.Equal(42, ready.Profile);
            Assert.Equal(player.Id, ready.Account.Id);
            Assert.Equal("msa", ready.Session.UserType);
        }
        Assert.True(scanStopped && loginStopped);
        Assert.Equal(mode != "success", preparation.IsCancellationRequested);
        Assert.False(limit.IsCancellationRequested);
    }

    [Fact]
    public async Task MicrosoftRefreshCannotReplaceADifferentProfile()
    {
        using var stub = new MicrosoftStub { Lifetime = 5 };
        using var http = new HttpClient(stub);
        var auth = new GameAuthenticationService(http, stub.WaitAsync);
        var account = await auth.LoginMicrosoftAsync();
        stub.PlayerId = Guid.NewGuid().ToString("N");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => InstanceService.ResolveLaunchSessionAsync(auth, account, default));
        Assert.Contains("不符", error.Message);
        Assert.Equal(account, Assert.Single(await auth.GetAccountsAsync(), x => x.IsSelected));
    }

    [Theory]
    [InlineData(GameAccountKind.Offline, null)]
    [InlineData(GameAccountKind.AuthlibInjector, null)]
    [InlineData(GameAccountKind.AuthlibInjector, "https://profiles.example.test")]
    [InlineData(GameAccountKind.Microsoft, "https://profiles.example.test")]
    public async Task LaunchSessionRejectsOtherProvidersBeforeResolvingTokens(GameAccountKind provider, string? server)
    {
        using var stub = new MicrosoftStub { Lifetime = 5 };
        using var http = new HttpClient(stub);
        var auth = new GameAuthenticationService(http, stub.WaitAsync);
        var player = await auth.LoginMicrosoftAsync();
        stub.Requests.Clear();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            InstanceService.ResolveLaunchSessionAsync(auth, player with { Kind = provider, AuthServerUrl = server }, default));
        Assert.Contains("Microsoft", error.Message);
        Assert.Empty(stub.Requests);
    }
}
