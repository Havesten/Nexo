using System.Collections.Immutable;
using System.Buffers.Binary;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nexo.Core.Contracts.Accounts;
using Nexo.Core.Storage;

namespace Nexo.Core.Accounts;

/// <summary>
/// Microsoft device authorization, Xbox Live, XSTS, Minecraft ownership and profile verification.
/// Credentials are protected for the current Windows user and renewed before launch.
/// </summary>
public sealed partial class GameAuthenticationService : IGameAuthenticationService
{
    // Public Device-Code OAuth client ID (overridable via NEXO_MS_CLIENT_ID).
    private static readonly string? DefaultPublicClientId = typeof(GameAuthenticationService).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
        .Cast<System.Reflection.AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "MicrosoftClientId")?.Value;
    private const string DeviceCodeEndpoint = "https://login.microsoftonline.com/consumers/oauth2/v2.0/devicecode";
    private const string TokenEndpoint = "https://login.microsoftonline.com/consumers/oauth2/v2.0/token";
    private const string XblAuthEndpoint = "https://user.auth.xboxlive.com/user/authenticate";
    private const string XstsAuthEndpoint = "https://xsts.auth.xboxlive.com/xsts/authorize";
    private const string McLoginEndpoint = "https://api.minecraftservices.com/authentication/login_with_xbox";
    private const string McProfileEndpoint = "https://api.minecraftservices.com/minecraft/profile";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private sealed record StoredAccountRecord(
        GameAccount Account,
        string? ProtectedMcAccessToken = null,
        string? ProtectedMsRefreshToken = null,
        string? ProtectedClientToken = null)
    {
        // Retain inactive records, including fields from launchers we no longer use.
        // Only a new Microsoft sign-in can replace an inactive Microsoft profile.
        [JsonIgnore] internal JsonElement? InactiveSource { get; init; }
        [JsonIgnore] internal bool Microsoft => Account.IsMicrosoftProfile && string.IsNullOrEmpty(ProtectedClientToken);
        [JsonIgnore] internal bool Available => Microsoft && InactiveSource is null &&
            (!string.IsNullOrWhiteSpace(ProtectedMsRefreshToken) ||
             !string.IsNullOrWhiteSpace(ProtectedMcAccessToken) && Account.TokenExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1));

        public static StoredAccountRecord Load(JsonElement entry)
        {
            if (entry.ValueKind != JsonValueKind.Object) throw new JsonException();
            var wrapped = entry.TryGetProperty(nameof(Account), out _);
            var record = wrapped
                ? entry.Deserialize<StoredAccountRecord>(JsonOptions)
                : new StoredAccountRecord(entry.Deserialize<GameAccount>(JsonOptions) ?? throw new JsonException());
            if (record?.Account is not { } a || a.Id == Guid.Empty || string.IsNullOrWhiteSpace(a.Username))
                throw new JsonException();

            // Validate protected storage once on load. A copied profile from another
            // Windows user can be retained without displaying it as signed in.
            if (record.Microsoft)
            {
                var renew = !string.IsNullOrWhiteSpace(UnprotectSecret(record.ProtectedMsRefreshToken));
                if (renew) return record;
                if (a.TokenExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1) &&
                    !string.IsNullOrWhiteSpace(UnprotectSecret(record.ProtectedMcAccessToken)))
                    return record with { ProtectedMsRefreshToken = null };
            }
            var source = wrapped ? entry.Clone() : JsonSerializer.SerializeToElement(new { Account = entry });
            return record with { InactiveSource = source };
        }
    }

    private readonly HttpClient _http;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly SemaphoreSlim _renameLock = new(1, 1);
    private List<StoredAccountRecord>? _records;

    public GameAuthenticationService(HttpClient? http = null)
    {
        _http = http ?? new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
    }

    public async Task<ImmutableArray<GameAccount>> GetAccountsAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedUnlockedAsync(ct).ConfigureAwait(false);
            return _records!.Where(r => r.Available).Select(r => r.Account).ToImmutableArray();
        }
        finally { _lock.Release(); }
    }

    async Task<ImmutableArray<string>> IGameAuthenticationService.ImportedPlayerNamesAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedUnlockedAsync(ct).ConfigureAwait(false);
            return [.. _records!.Where(r => r.Microsoft && r.InactiveSource is { } source &&
                source.TryGetProperty("ImportedProfile", out var flag) && flag.ValueKind == JsonValueKind.True)
                .Select(r => r.Account.Username).Distinct(StringComparer.OrdinalIgnoreCase)];
        }
        finally { _lock.Release(); }
    }

    private void SelectAvailableProfile(Guid? id = null)
    {
        var records = _records!;
        var chosen = id ?? records.FirstOrDefault(r => r.Available && r.Account.IsSelected)?.Account.Id
            ?? records.FirstOrDefault(r => r.Available)?.Account.Id;
        for (var i = 0; i < records.Count; i++)
        {
            var item = records[i];
            if (item.Available && item.Account.IsSelected != (item.Account.Id == chosen))
                records[i] = item with { Account = item.Account with { IsSelected = item.Account.Id == chosen } };
        }
    }

    public async Task<GameAccount> LoginMicrosoftAsync(Action<DeviceCodePrompt>? onDeviceCode = null, CancellationToken ct = default)
    {
        var clientId = ResolveClientId();

        var (msaAccessToken, msaRefreshToken) = await AuthorizeDeviceAsync(clientId, onDeviceCode, ct).ConfigureAwait(false);
        var (mcToken, expiresAt, profile) = await CompleteMinecraftAuthChainAsync(msaAccessToken, ct).ConfigureAwait(false);

        GameAccount savedAccount;
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedUnlockedAsync(ct).ConfigureAwait(false);
            var playerId = Guid.Parse(profile.Uuid);
            var existingIdx = _records!.FindIndex(r => r.Microsoft &&
                Guid.TryParse(r.Account.Uuid, out var savedId) && playerId == savedId);
            var previous = existingIdx >= 0 ? _records[existingIdx] : null;
            var id = previous?.Account.Id ?? Guid.NewGuid();
            savedAccount = new GameAccount(id, profile.Name, profile.Uuid, GameAccountKind.Microsoft, true, profile.SkinUrl, expiresAt);
            var record = new StoredAccountRecord(savedAccount, ProtectSecret(mcToken),
                ProtectSecret(msaRefreshToken) ?? previous?.ProtectedMsRefreshToken);
            ct.ThrowIfCancellationRequested();
            if (existingIdx >= 0) _records[existingIdx] = record;
            else _records.Add(record);
            SelectAvailableProfile(id);

            await SaveUnlockedAsync(ct).ConfigureAwait(false);
        }
        finally { _lock.Release(); }

        return savedAccount;
    }

    public Task<string?> ResolveAccessTokenAsync(Guid accountId, CancellationToken ct = default) =>
        ResolveTokenAsync(accountId, forLaunch: false, ct);

    Task<string?> IGameAuthenticationService.ResolveLaunchTokenAsync(Guid accountId, CancellationToken ct) =>
        ResolveTokenAsync(accountId, forLaunch: true, ct);

    private async Task<string?> ResolveTokenAsync(Guid accountId, bool forLaunch, CancellationToken ct)
    {
        await _refreshLock.WaitAsync(ct).ConfigureAwait(false);
        try { return await ResolveAccessTokenCoreAsync(accountId, forLaunch, ct).ConfigureAwait(false); }
        finally { _refreshLock.Release(); }
    }

    private async Task<string?> ResolveAccessTokenCoreAsync(Guid accountId, bool forLaunch, CancellationToken ct)
    {
        StoredAccountRecord? rec;
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedUnlockedAsync(ct).ConfigureAwait(false);
            rec = _records!.FirstOrDefault(r => r.Account.Id == accountId);
        }
        finally { _lock.Release(); }

        if (rec is not { Available: true }) return null;

        var cachedToken = UnprotectSecret(rec.ProtectedMcAccessToken);
        if (!string.IsNullOrWhiteSpace(cachedToken)
            && rec.Account.TokenExpiresAt is { } exp
            && exp > DateTimeOffset.UtcNow.AddMinutes(1))
        {
            if (!forLaunch) return cachedToken;
            var verified = await VerifyMinecraftProfileAsync(cachedToken, ct).ConfigureAwait(false);
            if (verified is { } profile)
            {
                await SavePlayerProfileAsync(rec, profile, ct).ConfigureAwait(false);
                return cachedToken;
            }
        }

        return (await RenewMicrosoftAsync(rec, ct).ConfigureAwait(false)).Token;
    }

    private static MicrosoftAccountException SignInRequired() =>
        new(MicrosoftAccountAction.SignIn, "微软正版登录凭据已过期，请点击「微软正版登录」重新授权。");

    // Caller holds _refreshLock. One renewal verifies ownership and identity and also
    // returns the profile fetched during that exchange, without another profile GET.
    private async Task<(string Token, MinecraftCosmeticProfile Cosmetics)> RenewMicrosoftAsync(
        StoredAccountRecord rec, CancellationToken ct)
    {
        var accountId = rec.Account.Id;
        var refreshToken = UnprotectSecret(rec.ProtectedMsRefreshToken);
        if (string.IsNullOrWhiteSpace(refreshToken)) throw SignInRequired();

        using var req = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = ResolveClientId(),
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["scope"] = "XboxLive.signin offline_access"
        });
        using var resp = await PostAccountAsync(TokenEndpoint, req, ct).ConfigureAwait(false);
        if (resp.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Unauthorized)
            throw SignInRequired();
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"刷新微软正版登录失败（HTTP {(int)resp.StatusCode}），请稍后重试。");

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var newMsaAccess = RequiredString(doc.RootElement, "access_token", "微软未返回有效的访问令牌。");
        var newMsaRefresh = ReadString(doc.RootElement, "refresh_token");
        if (string.IsNullOrWhiteSpace(newMsaRefresh)) newMsaRefresh = refreshToken;
        var (mcToken, expiresAt, profile) = await CompleteMinecraftAuthChainAsync(newMsaAccess, ct).ConfigureAwait(false);

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedUnlockedAsync(ct).ConfigureAwait(false);
            var idx = _records!.FindIndex(r => r.Available && r.Account.Id == accountId);
            if (idx < 0) throw new KeyNotFoundException("该游戏账户已被移除。");
            if (!Guid.TryParse(profile.Uuid, out var updatedId) || !Guid.TryParse(rec.Account.Uuid, out var originalId) || updatedId != originalId)
                throw new InvalidOperationException("刷新后档案与所选账户不符，请重新登录。");
            if (_records[idx].ProtectedMsRefreshToken != rec.ProtectedMsRefreshToken ||
                _records[idx].ProtectedMcAccessToken != rec.ProtectedMcAccessToken)
                throw new InvalidOperationException("游戏账户已更新，请重新选择游戏账户。");

            var current = _records[idx].Account;
            _records[idx] = new StoredAccountRecord(
                current with { Username = current.Username == rec.Account.Username ? profile.Name : current.Username,
                    Uuid = profile.Uuid, SkinUrl = current.SkinUrl == rec.Account.SkinUrl ? profile.SkinUrl : current.SkinUrl,
                    TokenExpiresAt = expiresAt },
                ProtectSecret(mcToken), ProtectSecret(newMsaRefresh));
            await SaveUnlockedAsync(ct).ConfigureAwait(false);
        }
        finally { _lock.Release(); }

        return (mcToken, profile.Cosmetics);
    }

    public async Task<MinecraftCosmeticProfile> GetMicrosoftCosmeticsAsync(Guid accountId, CancellationToken ct = default)
    {
        var token = await GetMicrosoftAccessTokenAsync(accountId, ct).ConfigureAwait(false);
        return (await FetchMicrosoftCosmeticsAsync(accountId, token, ct).ConfigureAwait(false)).Cosmetics;
    }

    public async Task<MinecraftCosmeticProfile> UploadMicrosoftSkinAsync(
        Guid accountId, string skinFilePath, string variant, CancellationToken ct = default)
    {
        var (contentType, fileName) = await ValidateSkinFileAsync(skinFilePath, ct).ConfigureAwait(false);
        var normalizedVariant = variant.Trim().ToLowerInvariant();
        if (normalizedVariant is not ("classic" or "slim"))
            throw new ArgumentException("皮肤模型请选择 Classic 或 Slim。", nameof(variant));

        var token = await GetMicrosoftAccessTokenAsync(accountId, ct).ConfigureAwait(false);
        await using var file = new FileStream(skinFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        using var multipart = new MultipartFormDataContent();
        multipart.Add(new StringContent(normalizedVariant), "variant");
        var skinContent = new StreamContent(file);
        skinContent.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        multipart.Add(skinContent, "file", fileName);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.minecraftservices.com/minecraft/profile/skins")
        {
            Content = multipart
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await SendAccountAsync(request, ct).ConfigureAwait(false);
        await EnsureMinecraftServiceSuccessAsync(response, "上传皮肤失败", ct).ConfigureAwait(false);

        return (await FetchMicrosoftCosmeticsAsync(accountId, token, ct).ConfigureAwait(false)).Cosmetics;
    }

    public async Task<MinecraftCosmeticProfile> SetMicrosoftCapeAsync(
        Guid accountId, string? capeId, CancellationToken ct = default)
    {
        var original = await GetMicrosoftAccessTokenAsync(accountId, ct).ConfigureAwait(false);
        var (token, current) = await FetchMicrosoftCosmeticsAsync(accountId, original, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(capeId)
            && !current.Capes.Any(cape => string.Equals(cape.Id, capeId, StringComparison.Ordinal)))
            throw new InvalidOperationException("该披风不属于当前微软账号，无法切换。请先刷新披风列表。");

        using var request = string.IsNullOrWhiteSpace(capeId)
            ? new HttpRequestMessage(HttpMethod.Delete, "https://api.minecraftservices.com/minecraft/profile/capes/active")
            : new HttpRequestMessage(HttpMethod.Put, "https://api.minecraftservices.com/minecraft/profile/capes/active")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { capeId }), Encoding.UTF8, "application/json")
            };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await SendAccountAsync(request, ct).ConfigureAwait(false);
        await EnsureMinecraftServiceSuccessAsync(response, "切换披风失败", ct).ConfigureAwait(false);

        return (await FetchMicrosoftCosmeticsAsync(accountId, token, ct).ConfigureAwait(false)).Cosmetics;
    }

    public async Task DownloadMicrosoftSkinAsync(Guid accountId, string outputPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(outputPath)) throw new ArgumentException("请选择皮肤保存位置。", nameof(outputPath));
        var cosmetics = await GetMicrosoftCosmeticsAsync(accountId, ct).ConfigureAwait(false);
        await DownloadSkinTextureAsync(cosmetics.SkinUrl ?? "", outputPath, ct).ConfigureAwait(false);
    }

    public async Task DownloadSkinTextureAsync(string skinUrl, string outputPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(outputPath)) throw new ArgumentException("请选择皮肤保存位置。", nameof(outputPath));
        if (!Uri.TryCreate(skinUrl, UriKind.Absolute, out var skinUri) || !skinUri.IsDefaultPort || skinUri.UserInfo.Length > 0
            || skinUri.Scheme is not ("http" or "https") || skinUri.Host != "textures.minecraft.net"
            || !skinUri.AbsolutePath.StartsWith("/texture/", StringComparison.Ordinal) || skinUri.AbsolutePath.Length <= 9
            || skinUri.Query.Length != 0 || skinUri.Fragment.Length != 0)
            throw new InvalidOperationException("当前账号没有可保存的正版材质。");

        // Older profiles may contain http URLs. Fetch only public textures over HTTPS,
        // without forwarding credentials or following redirects to another origin.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        ct = timeout.Token;
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://textures.minecraft.net" + skinUri.AbsolutePath);
        request.Options.Set(Minecraft.SettingsAwareHttpMessageHandler.NoRedirect, true);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        await EnsureMinecraftServiceSuccessAsync(response, "下载当前皮肤失败", ct).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength is > 10 * 1024 * 1024)
            throw new InvalidDataException("皮肤文件大小超出限制。");

        var fullPath = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var tempPath = fullPath + ".nexo-" + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using (var destination = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
                await CopyBoundedAsync(source, destination, 10 * 1024 * 1024, ct).ConfigureAwait(false);
            await ValidateSkinFileAsync(tempPath, ct, texture: true).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    public static bool IsValidPlayerName(string name) =>
        name is { Length: >= 3 and <= 16 } && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    public async Task<GameAccount> RenameMicrosoftPlayerAsync(Guid accountId, string name, CancellationToken ct = default)
    {
        if (!IsValidPlayerName(name)) throw new ArgumentException("玩家 ID 请输入 3 至 16 个英文字母、数字或下划线。");
        await _renameLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var token = await GetMicrosoftAccessTokenAsync(accountId, ct).ConfigureAwait(false);
            var previous = (await GetAccountsAsync(ct).ConfigureAwait(false)).FirstOrDefault(item => item.Id == accountId)
                ?? throw new KeyNotFoundException("未找到所选游戏账户。");
            if (name == previous.Username) throw new ArgumentException("请输入与当前玩家 ID 不同的新名称。");

            var url = $"{McProfileEndpoint}/name/{name}";
            using var check = new HttpRequestMessage(HttpMethod.Get, url + "/available");
            check.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var availability = await SendAccountAsync(check, ct).ConfigureAwait(false);
            await EnsureMinecraftServiceSuccessAsync(availability, "查询玩家 ID 失败", ct).ConfigureAwait(false);
            using var result = JsonDocument.Parse(await availability.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            switch (ReadString(result.RootElement, "status"))
            {
                case "AVAILABLE": break;
                case "DUPLICATE": throw new InvalidOperationException("此玩家 ID 已被使用，请换一个。");
                case "NOT_ALLOWED": throw new InvalidOperationException("此玩家 ID 不可使用，请更换。");
                default: throw new InvalidDataException("无法确认玩家 ID 是否可用，请稍后重试。");
            }
            using var update = new HttpRequestMessage(HttpMethod.Put, url);
            update.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await SendAccountAsync(update, ct).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
                throw new InvalidOperationException("暂时无法修改玩家 ID，请在官网查看改名冷却时间。");
            if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
                throw new InvalidOperationException("此玩家 ID 已被使用，请换一个。");
            await EnsureMinecraftServiceSuccessAsync(response, "修改玩家 ID 失败", ct).ConfigureAwait(false);

            // A successful name change is permanent on the server. Finish the local write even if the panel closed.
            await _lock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                await EnsureLoadedUnlockedAsync(CancellationToken.None).ConfigureAwait(false);
                var index = _records!.FindIndex(x => x.Available && x.Account.Id == accountId && x.Account.Uuid == previous.Uuid);
                if (index < 0) return previous with { Username = name, IsSelected = false };
                var account = _records[index].Account with { Username = name };
                _records[index] = _records[index] with { Account = account };
                await SaveUnlockedAsync(CancellationToken.None).ConfigureAwait(false);
                return account;
            }
            finally { _lock.Release(); }
        }
        finally { _renameLock.Release(); }
    }

    private async Task<string> GetMicrosoftAccessTokenAsync(Guid accountId, CancellationToken ct)
    {
        var accounts = await GetAccountsAsync(ct).ConfigureAwait(false);
        var account = accounts.FirstOrDefault(item => item.Id == accountId)
            ?? throw new KeyNotFoundException("未找到所选游戏账户。");
        return await ResolveAccessTokenAsync(account.Id, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("微软正版登录凭据已失效，请重新登录。");
    }

    private async Task<(string Token, MinecraftCosmeticProfile Cosmetics)> FetchMicrosoftCosmeticsAsync(
        Guid accountId, string token, CancellationToken ct)
    {
        StoredAccountRecord expected;
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedUnlockedAsync(ct).ConfigureAwait(false);
            expected = _records!.FirstOrDefault(item => item.Account.Id == accountId && item.Available)
                ?? throw new KeyNotFoundException("未找到所选微软正版账户。");
            if (UnprotectSecret(expected.ProtectedMcAccessToken) != token)
                throw new InvalidOperationException("游戏账户已更新，请重新选择游戏账户。");
        }
        finally { _lock.Release(); }

        using var request = new HttpRequestMessage(HttpMethod.Get, McProfileEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await SendAccountAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            // Only a rejected profile read can start a renewal. Never replay a profile
            // change automatically or reuse the old login after removal or replacement.
            await _refreshLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _lock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await EnsureLoadedUnlockedAsync(ct).ConfigureAwait(false);
                    if (!_records!.Any(item => item.Available && item.Account.Id == accountId &&
                        item.ProtectedMcAccessToken == expected.ProtectedMcAccessToken &&
                        item.ProtectedMsRefreshToken == expected.ProtectedMsRefreshToken))
                        throw new InvalidOperationException("游戏账户已更新，请重新选择游戏账户。");
                }
                finally { _lock.Release(); }
                return await RenewMicrosoftAsync(expected, ct).ConfigureAwait(false);
            }
            finally { _refreshLock.Release(); }
        }
        await EnsureMinecraftServiceSuccessAsync(response, "读取正版皮肤信息失败", ct).ConfigureAwait(false);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var profile = ReadPlayerProfile(document.RootElement);
        await SavePlayerProfileAsync(expected, profile, ct).ConfigureAwait(false);
        return (token, profile.Cosmetics);
    }

    private static MinecraftCosmeticProfile ReadCosmetics(JsonElement root)
    {
        string? skinUrl = null;
        string? skinVariant = null;
        if (root.TryGetProperty("skins", out var skins) && skins.ValueKind == JsonValueKind.Array)
        {
            var skin = skins.EnumerateArray().FirstOrDefault(item =>
                string.Equals(ReadString(item, "state"), "ACTIVE", StringComparison.OrdinalIgnoreCase));
            if (skin.ValueKind == JsonValueKind.Undefined)
                skin = skins.EnumerateArray().FirstOrDefault(item => item.ValueKind == JsonValueKind.Object && !item.TryGetProperty("state", out _));
            if (skin.ValueKind == JsonValueKind.Object)
            {
                skinUrl = ReadString(skin, "url");
                skinVariant = ReadString(skin, "variant");
            }
        }

        var capes = ImmutableArray.CreateBuilder<MinecraftCape>();
        if (root.TryGetProperty("capes", out var capeArray) && capeArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var cape in capeArray.EnumerateArray())
            {
                var id = ReadString(cape, "id");
                var alias = ReadString(cape, "alias");
                var url = ReadString(cape, "url");
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(alias) || string.IsNullOrWhiteSpace(url)) continue;
                capes.Add(new MinecraftCape(id, alias, url,
                    string.Equals(ReadString(cape, "state"), "ACTIVE", StringComparison.OrdinalIgnoreCase)));
            }
        }

        return new MinecraftCosmeticProfile(skinUrl, skinVariant, capes.ToImmutable());
    }

    private async Task SavePlayerProfileAsync(StoredAccountRecord expected, PlayerProfile profile, CancellationToken ct)
    {
        if (Guid.Parse(profile.Uuid) != Guid.Parse(expected.Account.Uuid))
            throw new InvalidOperationException("微软登录档案与所选玩家不符，请重新登录。");
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedUnlockedAsync(ct).ConfigureAwait(false);
            var index = _records!.FindIndex(x => x.Available && x.Account.Id == expected.Account.Id);
            if (index < 0 || _records[index].ProtectedMcAccessToken != expected.ProtectedMcAccessToken)
                throw new InvalidOperationException("游戏账户已更新，请重新选择游戏账户。");
            // A user may have renamed their character or uploaded a skin while this read was in flight.
            var current = _records[index];
            var account = current.Account with
            {
                Username = current.Account.Username == expected.Account.Username ? profile.Name : current.Account.Username,
                SkinUrl = current.Account.SkinUrl == expected.Account.SkinUrl ? profile.SkinUrl : current.Account.SkinUrl
            };
            if (current.Account == account) return;
            _records[index] = current with { Account = account };
            await SaveUnlockedAsync(ct).ConfigureAwait(false);
        }
        finally { _lock.Release(); }
    }

    private static async Task<(string ContentType, string FileName)> ValidateSkinFileAsync(string path, CancellationToken ct, bool texture = false)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException("请选择有效的 PNG 皮肤文件。", path);
        var info = new FileInfo(path);
        if (info.Length is < 24 or > 10 * 1024 * 1024)
            throw new InvalidDataException("皮肤文件大小须在 24 字节至 10 MB 之间。");

        var header = new byte[24];
        await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 24, useAsync: true))
        {
            await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        }
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (!header.AsSpan(0, 8).SequenceEqual(signature)
            || !header.AsSpan(12, 4).SequenceEqual("IHDR"u8))
            throw new InvalidDataException("皮肤文件不是有效的 PNG 图片。");

        var width = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(16, 4));
        var height = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(20, 4));
        if (texture)
        {
            if (width is < 64 or > 1024 || width % 64 != 0 || height != width && height != width / 2)
                throw new InvalidDataException("正版材质的图片尺寸无效。");
        }
        else if (width != 64 || height is not (32 or 64))
            throw new InvalidDataException("皮肤尺寸须为 64×64 或 64×32 像素。");

        return ("image/png", Path.GetFileName(path));
    }

    private static async Task EnsureMinecraftServiceSuccessAsync(HttpResponseMessage response, string message, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var detail = string.Empty;
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (document.RootElement.TryGetProperty("errorMessage", out var errorMessage))
                detail = errorMessage.GetString() ?? string.Empty;
        }
        catch { }
        throw new InvalidOperationException(string.IsNullOrWhiteSpace(detail)
            ? $"{message}（HTTP {(int)response.StatusCode}）。"
            : $"{message}：{detail}");
    }

    private static string? ReadString(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static async Task CopyBoundedAsync(Stream source, Stream destination, int maxBytes, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        var total = 0;
        while (true)
        {
            var read = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) return;
            total += read;
            if (total > maxBytes) throw new InvalidDataException("皮肤文件大小超出限制。");
            await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
    }

    public async Task SelectAccountAsync(Guid accountId, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedUnlockedAsync(ct).ConfigureAwait(false);
            var records = _records!;
            if (!records.Any(x => x.Available && x.Account.Id == accountId))
                throw new KeyNotFoundException("所选微软游戏账户不可用，请重新登录。");
            SelectAvailableProfile(accountId);
            await SaveUnlockedAsync(ct).ConfigureAwait(false);
        }
        finally { _lock.Release(); }
    }

    public async Task RemoveAccountAsync(Guid accountId, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedUnlockedAsync(ct).ConfigureAwait(false);
            if (_records!.RemoveAll(x => x.Available && x.Account.Id == accountId) == 0) return;
            SelectAvailableProfile();
            await SaveUnlockedAsync(ct).ConfigureAwait(false);
        }
        finally { _lock.Release(); }
    }

    private static string ResolveClientId()
    {
        var id = Environment.GetEnvironmentVariable("NEXO_MS_CLIENT_ID");
        if (string.IsNullOrWhiteSpace(id)) id = DefaultPublicClientId;
        if (string.IsNullOrWhiteSpace(id))
            throw new InvalidOperationException("此构建未配置微软登录，请设置 NEXO_MS_CLIENT_ID。");
        return id.Trim();
    }

    private static string? ProtectSecret(string? plain)
    {
        if (string.IsNullOrEmpty(plain)) return null;
        var bytes = Encoding.UTF8.GetBytes(plain);
        if (OperatingSystem.IsWindows())
            return "dpapi:" + Convert.ToBase64String(ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
        return "b64:" + Convert.ToBase64String(bytes);
    }

    private static string? UnprotectSecret(string? blob)
    {
        if (string.IsNullOrWhiteSpace(blob)) return null;
        try
        {
            if (blob.StartsWith("dpapi:", StringComparison.Ordinal) && OperatingSystem.IsWindows())
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(blob[6..]), null, DataProtectionScope.CurrentUser));
            if (!OperatingSystem.IsWindows() && blob.StartsWith("b64:", StringComparison.Ordinal))
                return Encoding.UTF8.GetString(Convert.FromBase64String(blob[4..]));
        }
        catch { }
        return null;
    }

    private async Task EnsureLoadedUnlockedAsync(CancellationToken ct)
    {
        if (_records is not null) return;
        NexoPaths.EnsureAll();
        if (LauncherStore.Exists(NexoPaths.AccountsFile))
        {
            try
            {
                var json = await LauncherStore.ReadAsync(NexoPaths.AccountsFile, ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException();
                var records = doc.RootElement.EnumerateArray().Select(StoredAccountRecord.Load).ToList();
                if (records.Select(r => r.Account.Id).Distinct().Count() != records.Count) throw new JsonException();
                _records = records;
                SelectAvailableProfile();
                return;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                throw new InvalidDataException("游戏账户数据异常，已保留原记录。", ex);
            }
        }

        _records = [];
    }

    private async Task SaveUnlockedAsync(CancellationToken ct)
    {
        NexoPaths.EnsureAll();
        try
        {
            var data = _records!.Select(record => record.InactiveSource is { } original ? (object)original : record);
            await LauncherStore.WriteAsync(NexoPaths.AccountsFile, JsonSerializer.Serialize(data, JsonOptions), ct).ConfigureAwait(false);
        }
        catch
        {
            _records = null;
            throw;
        }
    }
}
