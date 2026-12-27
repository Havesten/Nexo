using System.Collections.Immutable;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;

namespace Nexo.Core.Contracts.Downloads;

public enum ResourceCategory
{
    Modpack,
    GameCore,
    Mod,
    Shader,
    ResourcePack,
    DataPack,
    World,
    Aggregate
}

public enum DownloadSourceFilter
{
    All,
    Modrinth,
    CurseForge
}

public enum ResourceSortOrder
{
    Default,
    Relevance,
    Downloads,
    Follows,
    Newest,
    Updated
}

public sealed record DependencyPlan(ImmutableArray<ResourceSearchItem> ToInstall, ImmutableArray<string> Unresolved,
    ImmutableArray<string> Installed);

public sealed record ResourceDependency(
    string Id,
    string Name,
    string? Source,
    bool IsRequired = true,
    string? VersionId = null);

public sealed record ResourceFileVersion(
    string Id,
    string VersionNumber,
    string DisplayName,
    string Channel,
    string MinecraftVersion,
    string Loader,
    long SizeBytes,
    string FileName,
    string? DownloadUrl,
    ImmutableArray<ResourceDependency> Dependencies,
    ImmutableArray<string> SupportedMinecraftVersions = default,
    ImmutableArray<string> SupportedLoaders = default,
    string? Sha1 = null,
    DateTimeOffset? PublishedAt = null)
{
    // Embedded and incompatible items are informational. Never enqueue them as dependencies.
    internal ImmutableArray<RelatedReference> AdditionalRelations { get; init; } = [];
    public bool SupportsMinecraftVersion(string minecraftVersion) => SupportedMinecraftVersions.IsDefaultOrEmpty
        ? string.IsNullOrWhiteSpace(MinecraftVersion)
            || string.Equals(MinecraftVersion, minecraftVersion, StringComparison.OrdinalIgnoreCase)
        : SupportedMinecraftVersions.Contains(minecraftVersion, StringComparer.OrdinalIgnoreCase);

    public bool SupportsLoader(string loader) => SupportedLoaders.IsDefaultOrEmpty
        || SupportedLoaders.Contains(loader, StringComparer.OrdinalIgnoreCase);

    public string SizeLabel => SizeBytes switch
    {
        < 1024 => $"{SizeBytes} B",
        < 1_048_576 => $"{SizeBytes / 1024d:0.0} KB",
        < 1_073_741_824 => $"{SizeBytes / 1_048_576d:0.0} MB",
        _ => $"{SizeBytes / 1_073_741_824d:0.0} GB"
    };
    public string MinecraftVersionsLabel => SupportedMinecraftVersions.IsDefaultOrEmpty
        ? MinecraftVersion
        : string.Join(", ", SupportedMinecraftVersions);
    public string LoadersLabel => SupportedLoaders.IsDefaultOrEmpty
        ? Loader
        : string.Join(", ", SupportedLoaders);
}

public sealed record ResourceSearchQuery(
    string Keyword,
    ResourceCategory Category,
    string? MinecraftVersion = null,
    string? Loader = null,
    int Limit = 24,
    bool IncludeSnapshots = false,
    DownloadSourceFilter SourceFilter = DownloadSourceFilter.All,
    string? Tag = null,
    ResourceSortOrder SortOrder = ResourceSortOrder.Default,
    int Page = 1,
    string? ShaderLoader = null);

public sealed record FavoriteFolder(string Id, string Name, ImmutableArray<ResourceSearchItem> Items)
{
    [System.Text.Json.Serialization.JsonIgnore] public string Label => $"{Name}（{Items.Length}）";
}

internal sealed record SearchStage(string Target, int? Count = null);

public sealed record ResourceSearchPage(ImmutableArray<ResourceSearchItem> Items, bool HasNext,
    string? SourceWarning = null);

public sealed record CompanionModDownload(
    string DisplayName,
    string DownloadUrl,
    string FileName,
    string? Sha1 = null,
    long? Size = null)
{
    public string? Kind { get; init; }
}

public sealed record InstanceModification(GameInstance Original, string GameVersion, ImmutableArray<LoaderInfo> Loaders,
    ImmutableArray<CompanionModDownload> Companions)
{
    public bool Reinstall => Original.GameVersion == GameVersion && Companions.IsDefaultOrEmpty &&
        Original.Loaders.Where(l => l.Type != LoaderType.Vanilla).OrderBy(l => l.Type)
            .SequenceEqual(Loaders.Where(l => l.Type != LoaderType.Vanilla).OrderBy(l => l.Type));
}

public sealed record ResourceSearchItem(
    string Id,
    string Title,
    string Source,
    string Description,
    string MinecraftVersion,
    string Loader,
    long Downloads,
    long? SizeBytes,
    string? IconUrl,
    string? DownloadUrl,
    ImmutableArray<string> Tags,
    ImmutableArray<ResourceFileVersion> Files = default,
    ImmutableArray<ResourceDependency> Dependencies = default,
    string? TranslatedTitle = null,
    string? SelectedFileId = null,
    string? SelectedFileName = null,
    string? TranslationKey = null,
    string? SelectedLoader = null,
    string? SelectedLoaderVersion = null,
    string? CustomInstanceName = null,
    string? SecondaryLoader = null,
    string? SecondaryLoaderVersion = null,
    string? FabricApiDownloadUrl = null,
    string? FabricApiFileName = null,
    ImmutableArray<CompanionModDownload> CompanionMods = default,
    bool InstallOptiFineAsMod = false,
    string? AdditionalOptiFineVersion = null,
    string? Sha1 = null,
    string? Author = null,
    string? FavoriteNote = null)
{
    // Only used while merging search pages. Do not copy search indexes into saved favorites.
    public bool RequireNewFile { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public ResourceSearchItem? OtherSource { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? OtherSourceName => OtherSource?.Source;
    [System.Text.Json.Serialization.JsonIgnore]
    public string? AggregateCategory { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Compatibility { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? WikiUrl { get; init; }
    internal ImmutableArray<ProjectPicture> Gallery { get; init; }
    internal string? SearchVersions { get; init; }
    internal string? ClientSide { get; init; }
    internal string? ServerSide { get; init; }
    internal DateTimeOffset? SearchUpdated { get; init; }
    public bool CanQuickDownload => Loader is "mod" or "resourcepack" or "shader" or "world";
    public string DisplayTitle => string.IsNullOrWhiteSpace(TranslatedTitle) ? Title : TranslatedTitle;
}

/// <summary>
/// Identifies a game-core installation by both the Minecraft version and its loader.
/// Keeping the loader in the identity allows vanilla, Forge, Fabric, and other variants
/// of the same Minecraft version to be queued independently.
/// </summary>
public readonly record struct GameCoreInstallKey(string MinecraftVersion, string Loader, string? InstanceName = null)
{
    public static GameCoreInstallKey Create(string minecraftVersion, string? loader, string? instanceName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(minecraftVersion);
        var normalizedVersion = minecraftVersion.Trim().ToUpperInvariant();
        var normalizedLoader = string.IsNullOrWhiteSpace(loader) ? "VANILLA" : loader.Trim().ToUpperInvariant();
        return new GameCoreInstallKey(normalizedVersion, normalizedLoader, instanceName?.Trim().ToUpperInvariant());
    }
}

public sealed record DownloadSourceInfo(
    string Id,
    string Name,
    string BaseUrl,
    int? LatencyMs,
    bool IsHealthy,
    bool IsPinned)
{
    public string Measurement => !IsHealthy ? "连接失败" : LatencyMs is { } time ? $"{time} ms" : "未测速";
}

public readonly record struct DownloadQueueSnapshot(int RemainingFiles, int Connections, double BytesPerSecond);

public sealed record DownloadTaskProgress(
    Guid TaskId,
    string Title,
    string Stage,
    long CompletedBytes,
    long? TotalBytes,
    double SpeedBytesPerSecond,
    bool IsCompleted,
    bool IsFailed,
    string? ErrorMessage = null,
    string? GameVersion = null,
    bool IsCancelled = false,
    string? Loader = null,
    bool IsPaused = false,
    bool SupportsPause = true,
    Guid? InstalledInstanceId = null,
    string? InstanceName = null,
    bool IsSaveOnly = false,
    bool IsCancelling = false)
{
    // Installer percentages and file counts are not byte counts.
    public long NetworkBytes { get; init; }
    public long ReusedBytes { get; init; }
    public bool IsStageProgress { get; init; }
    public bool IsInstanceEdit { get; init; }
    public bool IsCommitting { get; init; }
    public bool IsActive => !IsCompleted && !IsFailed && !IsCancelled;
    public bool CanRetry => IsFailed || IsCancelled;
    public bool CanCancel => IsActive && !IsCancelling && !IsCommitting;
    public bool CanTogglePause => CanCancel && SupportsPause;
    public string PauseButtonLabel => IsPaused ? "继续" : "暂停";
    public double ProgressPercent => TotalBytes is > 0
        ? Math.Clamp(CompletedBytes * 100d / TotalBytes.Value, 0, 100)
        : IsCompleted ? 100 : 0;
    public string StatusLabel => IsPaused ? "已暂停"
        : IsCancelled ? "已取消"
        : IsFailed ? "失败"
        : IsCompleted ? "已完成"
        : Stage;
    public string SpeedLabel => IsPaused ? "已暂停" : SpeedBytesPerSecond switch
    {
        >= 1_048_576 => $"{SpeedBytesPerSecond / 1_048_576d:0.0} MB/s",
        >= 1_024 => $"{SpeedBytesPerSecond / 1_024d:0.0} KB/s",
        _ => $"{Math.Max(0, SpeedBytesPerSecond):0} B/s"
    };
}

public sealed record GameVersionManifestItem(
    string Id,
    string Type,
    DateTimeOffset ReleaseTime,
    string? ManifestUrl = null,
    string? Sha1 = null)
{
    public bool IsUnlisted { get; init; }
    public bool IsPreview => Type is "snapshot" or "pending";
}

public sealed record ManualDownloadItem(LoaderType Type, string GameVersion, string Version, string Title,
    string Channel, string FileName, string? DownloadUrl = null, string? Sha1 = null, bool IsServer = false)
{
    public bool IsClient => Type == LoaderType.Vanilla && !IsServer;
    public string ActionLabel => IsClient ? "保存客户端" : "另存为";
}

public interface IGameCoreInstallService
{
    internal Task<ImmutableArray<LoaderInfo>> InstallStagedAsync(
        Minecraft.GameInstallWorkspace workspace, string gameVersion, LoaderType loaderType, string? loaderVersion,
        Action<int, int, string?> fileProgress, IProgress<OperationProgress> progress,
        Func<CancellationToken, Task> waitIfPaused, Action<long> onBytesReceived, CancellationToken ct)
        => InstallAsync(gameVersion, loaderType, loaderVersion, fileProgress, progress, waitIfPaused, onBytesReceived, ct);

    Task<ImmutableArray<LoaderInfo>> InstallAsync(
        string gameVersion,
        LoaderType loaderType,
        Action<int, int>? fileProgress = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default);

    Task<ImmutableArray<LoaderInfo>> InstallAsync(
        string gameVersion,
        LoaderType loaderType,
        string? loaderVersion,
        Action<int, int>? fileProgress = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
        => InstallAsync(gameVersion, loaderType, fileProgress, progress, ct);

    Task<ImmutableArray<LoaderInfo>> InstallAsync(
        string gameVersion,
        LoaderType loaderType,
        string? loaderVersion,
        Action<int, int, string?>? fileProgress = null,
        IProgress<OperationProgress>? progress = null,
        Func<CancellationToken, Task>? waitIfPaused = null,
        Action<long>? onBytesReceived = null,
        CancellationToken ct = default)
        => InstallAsync(
            gameVersion,
            loaderType,
            loaderVersion,
            fileProgress is null ? null : (done, total) => fileProgress(done, total, null),
            progress,
            ct);
}

public interface IDownloadCenterService
{
    Task<ImmutableArray<GameVersionManifestItem>> GetGameVersionsAsync(bool includeSnapshots = false, CancellationToken ct = default);
    Task<ImmutableArray<GameVersionManifestItem>> RefreshGameVersionsAsync(CancellationToken ct = default);
    Task<ImmutableArray<ResourceSearchItem>> SearchAsync(ResourceSearchQuery query, CancellationToken ct = default);
    internal Task<ResourceSearchPage> SearchIndexedAsync(ResourceSearchQuery query, bool refresh,
        IProgress<SearchStage>? progress, CancellationToken ct);
    Task<ResourceSearchPage> SearchPageAsync(ResourceSearchQuery query, bool refresh = false, CancellationToken ct = default);
    internal Task<ImmutableArray<ResourceFileVersion>> GetPackCatalogueAsync(ResourceSearchItem item, CancellationToken ct);
    Task<ImmutableArray<ResourceFileVersion>> GetFilesAsync(ResourceSearchItem item, string? minecraftVersion = null, string? loader = null, CancellationToken ct = default);
    Task<ResourceSearchItem?> GetProjectAsync(Download.ResourceProjectLink project, CancellationToken ct = default);
    internal Task<ImmutableArray<ResourceDependency>> ResolveDependencyIdsAsync(ImmutableArray<ResourceDependency> dependencies, CancellationToken ct);
    internal Task<ProjectRelations> ReadProjectRelationsAsync(ResourceSearchItem project, ResourceFileVersion file,
        string? minecraft, string? loader, bool includeWiki, CancellationToken ct);
    Task<DependencyPlan> ResolveDependenciesAsync(ResourceSearchItem project, GameInstance target, CancellationToken ct = default);
    Task<ImmutableArray<ResourceSearchItem>> GetFavoritesAsync(CancellationToken ct = default);
    Task<bool> ToggleFavoriteAsync(ResourceSearchItem item, CancellationToken ct = default);
    Task<ImmutableArray<FavoriteFolder>> GetFavoriteFoldersAsync(CancellationToken ct = default);
    Task ResolveImportedFavoritesAsync(CancellationToken ct = default);
    Task<string> SaveFavoriteFolderAsync(string? id, string name, CancellationToken ct = default);
    Task DeleteFavoriteFolderAsync(string id, CancellationToken ct = default);
    Task<bool> ToggleFavoriteInFolderAsync(string folderId, ResourceSearchItem item, CancellationToken ct = default);
    Task<int> ChangeFavoritesAsync(string folderId, IEnumerable<ResourceSearchItem> items, bool add, CancellationToken ct = default);
    Task SetFavoriteNoteAsync(string folderId, ResourceSearchItem item, string note, CancellationToken ct = default);
    Task<ImmutableArray<ResourceSearchItem>> ResolveProjectsAsync(IEnumerable<Download.ResourceProjectLink> projects, CancellationToken ct = default);
    Task<Guid> EnqueueManualDownloadAsync(ManualDownloadItem item, string destination, CancellationToken ct = default);
    Task<Guid> EnqueueCustomDownloadAsync(string address, string folder, string name, CancellationToken ct = default);
    Task<Guid> EnqueueResourceSaveAsync(ResourceSearchItem item, string destination, CancellationToken ct = default);
    Task<Guid> EnqueueWorldDownloadAsync(ResourceSearchItem item, string folder, CancellationToken ct = default);
    Task<Guid> EnqueuePackPreviewAsync(PackPreview preview, string? name = null, CancellationToken ct = default);
    Task<Guid> EnqueueModpackImportAsync(string archivePath, CancellationToken ct = default);
    Task<Guid> EnqueueModificationAsync(InstanceModification change, CancellationToken ct = default);
    internal Task<ImmutableArray<Guid>> EnqueueResourcesAsync(ImmutableArray<(ResourceSearchItem Item, GameInstance Target)> entries,
        CancellationToken ct, string? world = null);
    Task<Guid> EnqueueInstallAsync(ResourceSearchItem item, Guid? targetInstanceId = null, CancellationToken ct = default, string? targetWorldDirectory = null);
    DownloadQueueSnapshot GetQueueSnapshot();
    Task<bool> CancelTaskAsync(Guid taskId);
    Task<bool> SetTaskPausedAsync(Guid taskId, bool paused);
    Task<bool> DeleteTaskAsync(Guid taskId);
    Task<Guid?> RetryTaskAsync(Guid taskId, CancellationToken ct = default);
    Task<ImmutableArray<DownloadSourceInfo>> GetSourcesAsync(bool runSpeedTest = false, CancellationToken ct = default);
    Task SetPinnedSourceAsync(string? sourceId, CancellationToken ct = default);
    IAsyncEnumerable<DownloadTaskProgress> WatchQueueAsync(CancellationToken ct = default);
}
