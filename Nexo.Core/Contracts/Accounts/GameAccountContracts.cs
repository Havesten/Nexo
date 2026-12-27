using System.Collections.Immutable;

namespace Nexo.Core.Contracts.Accounts;

public enum GameAccountKind
{
    // Retain the original values to read older account files without reinterpreting a provider.
    Microsoft = 0,
    AuthlibInjector = 1,
    Offline = 2
}

public sealed record GameAccount(
    Guid Id,
    string Username,
    string Uuid,
    [property: System.Text.Json.Serialization.JsonRequired] GameAccountKind Kind,
    bool IsSelected,
    string? SkinUrl = null,
    DateTimeOffset? TokenExpiresAt = null,
    string? AuthServerUrl = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsMicrosoftProfile => Kind == GameAccountKind.Microsoft && string.IsNullOrWhiteSpace(AuthServerUrl)
        && Id != Guid.Empty && Guid.TryParse(Uuid, out var playerId) && playerId != Guid.Empty && !string.IsNullOrWhiteSpace(Username);

    public bool HasSkin => !string.IsNullOrWhiteSpace(SkinUrl);
}

public enum MicrosoftAccountAction { SignIn, SetUpXbox, CheckFamilySettings, GetMinecraft, CreatePlayer }

public sealed class MicrosoftAccountException(MicrosoftAccountAction action, string message) : InvalidOperationException(message)
{
    public MicrosoftAccountAction Action { get; } = action;
}

public sealed record DeviceCodePrompt(
    string UserCode,
    string VerificationUri,
    string Message,
    int ExpiresInSeconds);

public sealed record MinecraftCape(string Id, string Alias, string Url, bool IsActive);

public sealed record MinecraftCosmeticProfile(
    string? SkinUrl,
    string? SkinVariant,
    ImmutableArray<MinecraftCape> Capes);

public interface IGameAuthenticationService
{
    Task<ImmutableArray<GameAccount>> GetAccountsAsync(CancellationToken ct = default);
    internal Task<ImmutableArray<string>> ImportedPlayerNamesAsync(CancellationToken ct = default);
    Task<GameAccount> LoginMicrosoftAsync(Action<DeviceCodePrompt>? onDeviceCode = null, CancellationToken ct = default);
    internal Task<string?> ResolveLaunchTokenAsync(Guid accountId, CancellationToken ct);
    Task<string?> ResolveAccessTokenAsync(Guid accountId, CancellationToken ct = default);
    Task<MinecraftCosmeticProfile> GetMicrosoftCosmeticsAsync(Guid accountId, CancellationToken ct = default);
    Task<GameAccount> RenameMicrosoftPlayerAsync(Guid accountId, string name, CancellationToken ct = default);
    Task<MinecraftCosmeticProfile> UploadMicrosoftSkinAsync(Guid accountId, string skinFilePath, string variant, CancellationToken ct = default);
    Task<MinecraftCosmeticProfile> SetMicrosoftCapeAsync(Guid accountId, string? capeId, CancellationToken ct = default);
    Task DownloadMicrosoftSkinAsync(Guid accountId, string outputPath, CancellationToken ct = default);
    Task DownloadSkinTextureAsync(string skinUrl, string outputPath, CancellationToken ct = default);
    Task SelectAccountAsync(Guid accountId, CancellationToken ct = default);
    Task RemoveAccountAsync(Guid accountId, CancellationToken ct = default);
}
