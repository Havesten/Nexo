using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Configuration;

public sealed partial class GlobalSettingsService
{
    private const string ProtectedPasswordField = "ProtectedProxyPassword";
    private static readonly byte[] ProxyPurpose = "Nexo / HTTP Proxy"u8.ToArray();

    // Accept old configurations that placed credentials inside a proxy URI. Never write them back there.
    internal static NetworkSettings NormalizeProxy(NetworkSettings network)
    {
        var raw = network.ProxyAddress?.Trim();
        if (string.IsNullOrEmpty(raw)) return network with { ProxyAddress = null };
        if (!MinecraftLauncherFactory.TryParseProxyUri(raw, out var uri))
        {
            if (raw.Contains('@')) throw new InvalidDataException("代理地址格式无效，请单独填写用户名和密码。");
            return network;
        }
        if (uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0) return network;
        var plain = new UriBuilder(uri) { UserName = "", Password = "", Fragment = "", Query = "" }.Uri;
        var fields = uri.UserInfo.Split(':', 2);
        return network with
        {
            ProxyAddress = plain.GetLeftPart(UriPartial.Authority),
            ProxyUsername = string.IsNullOrWhiteSpace(network.ProxyUsername) && fields[0].Length > 0
                ? Uri.UnescapeDataString(fields[0]) : network.ProxyUsername,
            ProxyPassword = string.IsNullOrEmpty(network.ProxyPassword) && fields.Length == 2
                ? Uri.UnescapeDataString(fields[1]) : network.ProxyPassword
        };
    }

    internal static string SerializeLocal(GlobalSettings settings)
    {
        var local = settings with { Network = settings.Network with { ProxyPassword = null } };
        var root = JsonSerializer.SerializeToNode(local, JsonOptions)!;
        void Protect(JsonNode section, string name, string? value, byte[] purpose)
        {
            if (string.IsNullOrEmpty(value)) return;
            var bytes = Encoding.UTF8.GetBytes(value);
            try { section[name] = Convert.ToBase64String(ProtectedData.Protect(bytes, purpose, DataProtectionScope.CurrentUser)); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        Protect(root[nameof(GlobalSettings.Network)]!, ProtectedPasswordField, settings.Network.ProxyPassword, ProxyPurpose);
        return root.ToJsonString(JsonOptions);
    }

    internal static GlobalSettings DeserializeLocal(string json, out bool migrate)
    {
        using var document = JsonDocument.Parse(json);
        var settings = document.Deserialize<GlobalSettings>(JsonOptions) ?? throw new JsonException("设置文件为空。");
        if (settings.Network is null) throw new JsonException("设置文件缺少网络选项。");
        var network = NormalizeProxy(settings.Network);
        migrate = network != settings.Network || !string.IsNullOrEmpty(network.ProxyPassword);
        if (document.RootElement.TryGetProperty(nameof(GlobalSettings.Network), out var config) &&
            config.TryGetProperty(ProtectedPasswordField, out var protectedValue) && protectedValue.ValueKind == JsonValueKind.String)
        {
            try
            {
                var bytes = ProtectedData.Unprotect(protectedValue.GetBytesFromBase64(), ProxyPurpose, DataProtectionScope.CurrentUser);
                try { network = network with { ProxyPassword = Encoding.UTF8.GetString(bytes) }; }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                // A portable folder may be opened by a different Windows user. Keep all unrelated settings.
                network = network with { ProxyPassword = null };
            }
        }
        if (settings.Download is null) throw new JsonException("设置文件缺少下载选项。");
        // Rewrite retired appearance preferences on the first read, including any saved subscription URL.
        if (document.RootElement.TryGetProperty(nameof(GlobalSettings.Appearance), out var appearance) &&
            appearance.ValueKind == JsonValueKind.Object)
            migrate |= appearance.EnumerateObject().Any(x => x.Name is "Hidden" or "HomepageUrl" or "HomepageMode"
                or "HomepagePreset" or "MusicVolume" or "ShuffleMusic" or "PlayMusicOnStartup" or "MusicInGame");
        return settings with { Network = network };
    }

    internal static string ExportPortable(GlobalSettings settings)
    {
        var network = NormalizeProxy(settings.Network) with
        {
            ProxyUsername = null, ProxyPassword = null, DownloadNodes = null, UseDownloadNodes = false
        };
        return JsonSerializer.Serialize(settings with
        {
            Network = network,
            // Export compatibility flags without references to this PC's private appearance files.
            Launch = settings.Launch with { GameFixes = settings.Launch.GameFixes is { } fix ?
                fix with { Skin = null, Cape = null, Slim = false, OnlyMissing = false } : null },
        }, JsonOptions);
    }

    internal static GlobalSettings ImportPortable(string json, GlobalSettings current, bool includeLaunchCommands = false)
    {
        var imported = JsonSerializer.Deserialize<GlobalSettings>(json, JsonOptions) ?? throw new JsonException("设置文件为空。");
        if (imported.Download is null || imported.Launch is null || imported.Network is null || imported.Compatibility is null || imported.Appearance is null)
            throw new JsonException("设置文件内容不完整。");
        var network = NormalizeProxy(imported.Network);
        var local = current.Network;
        var sameProxy = MinecraftLauncherFactory.TryParseProxyUri(network.ProxyAddress, out var incoming) &&
            MinecraftLauncherFactory.TryParseProxyUri(local.ProxyAddress, out var existing) &&
            incoming.Scheme == existing.Scheme && incoming.IdnHost.Equals(existing.IdnHost, StringComparison.OrdinalIgnoreCase) &&
            incoming.Port == existing.Port;
        var launch = includeLaunchCommands ? imported.Launch : imported.Launch with
        {
            DefaultJvmPrefixArgs = current.Launch.DefaultJvmPrefixArgs,
            DefaultGameSuffixArgs = current.Launch.DefaultGameSuffixArgs,
            PreLaunchCommand = current.Launch.PreLaunchCommand,
            WaitPreLaunchCommand = current.Launch.WaitPreLaunchCommand
        };
        var localFix = current.Launch.GameFixes;
        if (launch.GameFixes is { } flags)
            launch = launch with { GameFixes = flags with
            {
                Skin = localFix?.Skin, Cape = localFix?.Cape, Slim = localFix?.Slim ?? false, OnlyMissing = localFix?.OnlyMissing ?? false
            }};
        else launch = launch with { GameFixes = localFix };
        return Normalize(imported with
        {
            Launch = launch,
            Network = network with
            {
                DownloadNodes = local.DownloadNodes, UseDownloadNodes = local.UseDownloadNodes,
                ProxyUsername = sameProxy ? local.ProxyUsername : null,
                ProxyPassword = sameProxy ? local.ProxyPassword : null
            }
        });
    }
}
