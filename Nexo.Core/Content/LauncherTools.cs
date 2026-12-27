using System.Buffers.Binary;
using System.Text.Json;
using Nexo.Core.Accounts;
using Nexo.Core.Minecraft;
using Nexo.Core.Storage;

namespace Nexo.Core.Content;

public sealed record LauncherToolState(Guid LauncherId, long LaunchCount, string? DownloadFolder);

public static class LauncherTools
{
    private static readonly SemaphoreSlim StateGate = new(1, 1);

    public static async Task<LauncherToolState> UpdateStateAsync(bool increment = false, string? downloadFolder = null, CancellationToken ct = default)
    {
        await StateGate.WaitAsync(ct).ConfigureAwait(false);
        var path = Path.Combine(NexoPaths.DataRoot, "tools.json");
        try
        {
            NexoPaths.EnsureAll();
            LauncherToolState? state = null;
            if (LauncherStore.Read(path) is { } saved)
                state = JsonSerializer.Deserialize<LauncherToolState>(saved);
            if (state is not null && state.LauncherId != Guid.Empty && !increment && string.IsNullOrWhiteSpace(downloadFolder)) return state;
            state ??= new(Guid.NewGuid(), 0, null);
            if (state.LauncherId == Guid.Empty) state = state with { LauncherId = Guid.NewGuid() };
            if (increment) state = state with { LaunchCount = Math.Max(0, state.LaunchCount) + 1 };
            if (!string.IsNullOrWhiteSpace(downloadFolder)) state = state with { DownloadFolder = Path.GetFullPath(downloadFolder) };
            await LauncherStore.WriteAsync(path, JsonSerializer.Serialize(state), ct).ConfigureAwait(false);
            return state;
        }
        finally
        {
            StateGate.Release();
        }
    }

    public static Uri AchievementUri(string block, string title, string line, string extra)
    {
        block = block.Trim();
        if (block.Length is 0 or > 50 || !block.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_'))
            throw new ArgumentException("物品 ID 只能包含小写字母、数字和下划线。");
        static string Encode(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 50 || value.Trim() is "." or ".." || value.Any(char.IsControl))
                throw new ArgumentException("请填写成就名称和第一行描述，每项不超过 50 个字符。");
            return Uri.EscapeDataString(value.Trim().Replace(" ", "..", StringComparison.Ordinal));
        }
        var suffix = string.IsNullOrWhiteSpace(extra) ? "" : "/" + Encode(extra);
        return new Uri($"https://minecraft-api.com/api/achivements/{block}/{Encode(title)}/{Encode(line)}{suffix}");
    }

    public static async Task<byte[]> GetAchievementAsync(HttpClient client, string block, string title, string line,
        string extra, CancellationToken ct = default)
    {
        var uri = AchievementUri(block, title, line, extra);
        var bytes = await FetchAsync(client, uri, 2 * 1024 * 1024, ct).ConfigureAwait(false);
        CheckPng(bytes, 4096, 1024);
        return bytes;
    }

    private sealed record PlayerTextures(Uri? Skin, Uri? Cape, bool Slim);
    internal sealed record Appearance(byte[]? Skin, byte[]? Cape, bool Slim);

    private static async Task<PlayerTextures> GetPlayerTexturesAsync(HttpClient client, string player, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        player = player.Trim();
        if (!GameAuthenticationService.IsValidPlayerName(player))
            throw new ArgumentException("玩家 ID 请输入 3 至 16 个英文字母、数字或下划线。");
        var lookup = new Uri("https://api.mojang.com/users/profiles/minecraft/" + player);
        using var idDoc = JsonDocument.Parse(await FetchAsync(client, lookup, 32768, ct).ConfigureAwait(false));
        if (!idDoc.RootElement.TryGetProperty("id", out var id) || !Guid.TryParseExact(id.GetString(), "N", out var uuid))
            throw new InvalidDataException("未找到该玩家。");
        var profile = new Uri($"https://sessionserver.mojang.com/session/minecraft/profile/{uuid:N}");
        using var doc = JsonDocument.Parse(await FetchAsync(client, profile, 262144, ct).ConfigureAwait(false));
        return ReadPlayerTextures(doc.RootElement);
    }

    public static async Task<byte[]> GetPlayerSkinAsync(HttpClient client, string player, CancellationToken ct = default)
    {
        var skin = (await GetPlayerTexturesAsync(client, player, ct).ConfigureAwait(false)).Skin
            ?? throw new InvalidDataException("该玩家没有可下载的自定义皮肤。");
        var bytes = await FetchAsync(client, skin, 2 * 1024 * 1024, ct).ConfigureAwait(false);
        CheckPng(bytes, 1024, 1024, skin: true);
        return bytes;
    }

    // Only the explicit preview action reads a public profile. Launching always uses the local copies.
    internal static async Task<Appearance> GetPlayerAppearanceAsync(HttpClient client, string player, CancellationToken ct)
    {
        var profile = await GetPlayerTexturesAsync(client, player, ct).ConfigureAwait(false);
        async Task<byte[]?> Download(Uri? url, bool cape)
        {
            if (url == null) return null;
            var bytes = await FetchAsync(client, url, 4 * 1024 * 1024, ct).ConfigureAwait(false);
            GameFixes.ValidateImage(bytes, cape);
            return bytes;
        }
        if (profile.Skin == null && profile.Cape == null) throw new InvalidDataException("该玩家没有公开的皮肤或披风。");
        var skin = Download(profile.Skin, false);
        var cape = Download(profile.Cape, true);
        await Task.WhenAll(skin, cape).ConfigureAwait(false);
        return new(await skin.ConfigureAwait(false), await cape.ConfigureAwait(false), profile.Slim);
    }

    internal static Uri ReadPlayerSkin(JsonElement profile) => ReadPlayerTextures(profile).Skin
        ?? throw new InvalidDataException("该玩家没有可下载的自定义皮肤。");

    private static PlayerTextures ReadPlayerTextures(JsonElement profile)
    {
        static Uri? Address(JsonElement item) =>
            item.ValueKind == JsonValueKind.Object && item.TryGetProperty("url", out var url) &&
            url.ValueKind == JsonValueKind.String && Uri.TryCreate(url.GetString(), UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https" && uri.Host == "textures.minecraft.net" && uri.IsDefaultPort &&
            uri.UserInfo.Length == 0 && uri.AbsolutePath.StartsWith("/texture/", StringComparison.Ordinal) &&
            uri.AbsolutePath.Length is > 9 and <= 137 && uri.AbsolutePath[9..].All(char.IsAsciiHexDigit)
                ? new Uri("https://textures.minecraft.net" + uri.AbsolutePath) : null;

        if (profile.ValueKind == JsonValueKind.Object && profile.TryGetProperty("properties", out var properties)
            && properties.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in properties.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("name", out var name) ||
                    name.ValueKind != JsonValueKind.String || name.GetString() != "textures" ||
                    !entry.TryGetProperty("value", out var encoded) || encoded.ValueKind != JsonValueKind.String) continue;
                using var data = JsonDocument.Parse(Convert.FromBase64String(encoded.GetString() ?? ""));
                if (!data.RootElement.TryGetProperty("textures", out var textures) || textures.ValueKind != JsonValueKind.Object) continue;
                textures.TryGetProperty("SKIN", out var skin);
                textures.TryGetProperty("CAPE", out var cape);
                var slim = skin.ValueKind == JsonValueKind.Object && skin.TryGetProperty("metadata", out var metadata)
                    && metadata.ValueKind == JsonValueKind.Object && metadata.TryGetProperty("model", out var model)
                    && model.ValueKind == JsonValueKind.String && model.GetString() == "slim";
                return new(Address(skin), Address(cape), slim);
            }
        }
        return new(null, null, false);
    }

    public static void CheckPng(ReadOnlySpan<byte> data, int maxWidth, int maxHeight, bool skin = false)
    {
        if (data.Length < 33 || !data[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            !data[12..16].SequenceEqual("IHDR"u8))
            throw new InvalidDataException("未获取到有效的 PNG 图片。");
        var w = BinaryPrimitives.ReadInt32BigEndian(data[16..]);
        var h = BinaryPrimitives.ReadInt32BigEndian(data[20..]);
        if (w < 1 || h < 1 || w > maxWidth || h > maxHeight || skin && (w % 64 != 0 || h != w && h != w / 2))
            throw new InvalidDataException("图片尺寸不符合要求。");
    }

    private static async Task<byte[]> FetchAsync(HttpClient client, Uri uri, int maximum, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(18));
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
            throw new InvalidOperationException("请求过于频繁，请稍后重试。");
        if (response.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.NoContent)
            throw new InvalidOperationException("没有找到对应的玩家或图片，请检查输入。");
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > maximum) throw new InvalidDataException("返回的数据过大。");
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = new byte[16384];
        while (true)
        {
            var n = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
            if (n == 0) return memory.ToArray();
            if (memory.Length + n > maximum) throw new InvalidDataException("返回的数据过大。");
            memory.Write(buffer, 0, n);
        }
    }
}
