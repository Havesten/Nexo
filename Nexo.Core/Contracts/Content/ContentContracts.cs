using System.Collections.Immutable;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Downloads;

namespace Nexo.Core.Contracts.Content;

public sealed record ModEntry(
    string Id,
    string DisplayName,
    string FileName,
    string FilePath,
    string Version,
    bool IsEnabled,
    string? AvailableUpdateVersion = null,
    int EmbeddedModCount = 0,
    string? UpdateDownloadUrl = null,
    string? UpdateFileName = null,
    string? ConflictReason = null,
    ImmutableArray<ModDependencyInfo> MissingDependencies = default)
{
    public long SizeBytes { get; init; }
    public DateTime ModifiedUtc { get; init; }
    public bool IsDuplicate { get; init; }
    public string? IconEntry { get; init; }
    public string? Description { get; init; }
    public string? Authors { get; init; }
    public string? Homepage { get; init; }
    public string? License { get; init; }
    public string? MinecraftRange { get; init; }
    public bool ClientOnly { get; init; }
    public string Loader { get; init; } = "";
    public ImmutableArray<EmbeddedModInfo> EmbeddedMods { get; init; } = [];
    public ImmutableArray<ModDependencyRelation> Dependencies { get; init; } = [];
    public ImmutableArray<ModConflict> Conflicts { get; init; } = [];
    public bool HasEmbeddedMods => EmbeddedModCount > 0;
    public string? ProjectId { get; init; }
    public string? ProjectSource { get; init; }
    public string? UpdateSha1 { get; init; }
    public uint? UpdateFingerprint { get; init; }
    public long? UpdateSize { get; init; }
    public string? CurrentSha1 { get; init; }
    public string? ProjectVersion { get; init; }
    public DateTimeOffset? ProjectPublishedAt { get; init; }
    public string ListTitle { get; init; } = DisplayName;
    public string ListSubtitle { get; init; } = FileName;
    public bool HasUpdate => !string.IsNullOrWhiteSpace(AvailableUpdateVersion) && !string.IsNullOrWhiteSpace(UpdateDownloadUrl);
    public bool HasConflict => !string.IsNullOrWhiteSpace(ConflictReason);
    public bool HasMissingDependencies => !MissingDependencies.IsDefaultOrEmpty;
    public string MissingDependenciesLabel => HasMissingDependencies
        ? $"缺少前置：{string.Join("、", MissingDependencies.Select(x => x.Id))}"
        : "";
}

public sealed record ModDependencyInfo(string Id, string VersionRange, bool IsRequired = true)
{
    // Remote project titles can be shared by unrelated projects or differ by locale.
    internal string? DisplayName { get; init; }
    internal string? Identity { get; init; }
}

public enum ModDependencyStatus { Installed, Disabled, Bundled, VersionMismatch, Missing }

public sealed record ModDependencyRelation(string DeclaredBy, ModDependencyInfo Dependency, ModDependencyStatus Status,
    ImmutableArray<string> Providers, ImmutableArray<string> ActiveProviderPaths)
{
    internal ImmutableArray<string> OtherProviderPaths { get; init; } = [];
    public bool IsProblem => Dependency.IsRequired && Status is ModDependencyStatus.Missing
        or ModDependencyStatus.Disabled or ModDependencyStatus.VersionMismatch;
    public string StateLabel => Status switch
    {
        ModDependencyStatus.Installed => "已安装",
        ModDependencyStatus.Bundled => "已内嵌",
        ModDependencyStatus.Disabled => "前置已禁用",
        ModDependencyStatus.VersionMismatch => "版本不匹配",
        _ => "缺少前置"
    };
}

public sealed record ModConflict(string Source, string Other, bool Hard, string OtherFilePath);

public sealed record EmbeddedModInfo(string Id, string Name, string Version, string FileName)
{
    public int Depth { get; init; } = 1;
    public string Loader { get; init; } = "";
    public string PathInArchive { get; init; } = "";
    public bool IsSelected { get; init; } = true;
    public string? Note { get; init; }
}

public sealed record FabricApiVersionOption(string VersionId, string DisplayName, string FileName, string DownloadUrl);

public sealed record LoaderVersionOption(
    string Version,
    string DisplayVersion,
    bool IsStable = true,
    bool IsRecommended = false,
    string ChannelBadge = "稳定",
    string? ReleaseDate = null,
    string? Branch = null,
    string? RequiredForgeVersion = null,
    bool HasForgeMetadata = false,
    string? DownloadUrl = null,
    string? FileName = null)
{
    public string? DownloadSha1 { get; init; }
    public long? DownloadSize { get; init; }
    public string ForgeCompatibilityLabel => !HasForgeMetadata
        ? ""
        : RequiredForgeVersion switch
        {
            null => "不兼容 Forge",
            "" => "兼容 Forge",
            _ when RequiredForgeVersion.Contains('.') => $"Forge {RequiredForgeVersion}",
            _ => $"Forge #{RequiredForgeVersion}"
        };
}

public sealed record InstalledCompanion(string Kind, string Version, string FileName, string Sha1, long Size)
{
    internal DateTime WriteUtc { get; init; }
}

public sealed record LoaderComponentState(
    LoaderType Type,
    string DisplayName,
    string? InstalledVersion,
    string? LatestVersion,
    bool IsCompatible,
    bool IsLocked = false,
    string? Note = null);

public sealed record WorldSaveEntry(
    string Name,
    string DirectoryPath,
    string GameMode,
    long SizeBytes,
    DateTimeOffset LastModified,
    int DatapackCount,
    DateTimeOffset? LastPlayed = null,
    string? IconPath = null)
{
    public string SizeLabel => SizeBytes < 0 ? "…" : SizeBytes >= 1024 * 1024
        ? $"{SizeBytes / (1024d * 1024d):0.0} MB"
        : $"{Math.Max(1, SizeBytes / 1024)} KB";
    public string LastPlayedLabel => LastPlayed?.ToLocalTime().ToString("g") ?? "游玩时间未知";
    public DateTime IconWrittenUtc { get; init; }
    public long IconSize { get; init; }
    public bool HasIcon => !string.IsNullOrWhiteSpace(IconPath);
}

public sealed record SaveBackupEntry(
    string FilePath,
    string Name,
    long SizeBytes,
    DateTimeOffset CreatedAt)
{
    public string SizeLabel => SizeBytes >= 1024 * 1024
        ? $"{SizeBytes / (1024d * 1024):0.0} MB"
        : $"{Math.Max(1, SizeBytes / 1024)} KB";
}

public sealed record DatapackEntry(
    string Name,
    string FilePath,
    bool IsEnabled,
    long SizeBytes)
{
    public string SizeLabel => SizeBytes >= 1024 * 1024
        ? $"{SizeBytes / (1024d * 1024):0.0} MB"
        : SizeBytes > 0
            ? $"{Math.Max(1, SizeBytes / 1024)} KB"
            : "目录";
    public string ToggleLabel => IsEnabled ? "禁用" : "启用";
}

public enum WorldSaveGameMode
{
    Survival,
    Creative,
    Adventure,
    Spectator,
    Hardcore
}

public enum WorldSaveDifficulty
{
    Peaceful,
    Easy,
    Normal,
    Hard
}

public readonly record struct WorldSpawnPoint(int X, int Y, int Z)
{
    public string DisplayText => $"{X} / {Y} / {Z}";
}

/// <summary>Metadata and editable settings read from a world's level.dat file.</summary>
public sealed record WorldSaveDetails(
    string Name,
    string DirectoryPath,
    string? VersionName,
    int? VersionId,
    long? Seed,
    DateTimeOffset? LastPlayed,
    WorldSpawnPoint? SpawnPoint,
    WorldSaveGameMode GameMode,
    WorldSaveDifficulty? Difficulty,
    bool IsDifficultyLocked,
    bool IsHardcore,
    bool AllowCommands,
    TimeSpan PlayTime,
    bool CanEditCommands,
    bool CanEditDifficulty)
{
    public bool CanEditSettings => CanEditCommands || CanEditDifficulty;
    public string VersionLabel => VersionName is null
        ? "未知版本"
        : VersionId is { } id ? $"{VersionName} ({id})" : VersionName;
    public string SeedLabel => Seed?.ToString() ?? "无法读取";
    public string LastPlayedLabel => LastPlayed?.ToLocalTime().ToString("g") ?? "无法读取";
    public string PlayTimeLabel => PlayTime.TotalDays >= 1
        ? $"{(int)PlayTime.TotalDays} 天 {PlayTime.Hours} 小时"
        : PlayTime.TotalHours >= 1
            ? $"{(int)PlayTime.TotalHours} 小时 {PlayTime.Minutes} 分钟"
            : $"{PlayTime.TotalMinutes:0} 分钟";
    public string GameModeLabel => GameMode switch
    {
        WorldSaveGameMode.Creative => "创造",
        WorldSaveGameMode.Adventure => "冒险",
        WorldSaveGameMode.Spectator => "旁观",
        WorldSaveGameMode.Hardcore => "极限",
        _ => "生存"
    };
}

/// <summary>Nullable fields mean that the corresponding setting should remain unchanged.</summary>
public sealed record WorldSaveChanges(
    bool? AllowCommands = null,
    WorldSaveDifficulty? Difficulty = null,
    bool? LockDifficulty = null)
{
    public bool IsEmpty => AllowCommands is null && Difficulty is null && LockDifficulty is null;
}

public enum InstanceResourceKind
{
    ResourcePack,
    ShaderPack,
    Schematic,
    Screenshot,
    DataPack
}

public sealed record LocalFileImport(InstanceResourceKind? Kind, string? SchematicFolder = null, bool EnableMods = false);

public sealed record InstanceResourceEntry(
    string Name,
    string FilePath,
    InstanceResourceKind Kind,
    long SizeBytes,
    DateTimeOffset ModifiedAt,
    bool IsActive = false)
{
    public bool IsDirectory { get; init; }
    public bool CanEnterFolder => IsDirectory && Kind == InstanceResourceKind.Schematic;
    public string? Description { get; init; }
    public string? Issue { get; init; }
    public ModEntry? Update { get; init; }
    public bool HasIssue => !string.IsNullOrEmpty(Issue);
    public bool HasUpdate => Update?.HasUpdate == true;
    public string? UpdateLabel => HasUpdate ? $"可更新至 {Update!.AvailableUpdateVersion}" : null;
    public string StateLabel => IsActive ? "已启用" : "已禁用";
    public string ToggleLabel => IsActive ? "禁用" : "启用";
    public string SizeLabel => IsDirectory ? "目录" : SizeBytes >= 1024 * 1024
        ? $"{SizeBytes / (1024d * 1024):0.0} MB" : $"{Math.Max(1, SizeBytes / 1024)} KB";
}

[Flags]
public enum ServerTextStyle { Normal = 0, Bold = 1, Italic = 2, Underline = 4, Strikethrough = 8, Obfuscated = 16 }

public readonly record struct ServerTextRun(string Text, int? Color, ServerTextStyle Style);

public sealed record ServerEntry(
    string Name,
    string Address,
    bool IsOnline,
    int? LatencyMs = null,
    string? PlayersSummary = null,
    string? Version = null,
    string? Description = null,
    ImmutableArray<string> PlayerSamples = default,
    string? FaviconDataUri = null)
{
    public int EntryIndex { get; init; } = -1;
    public ImmutableArray<ServerTextRun> Motd { get; init; } = [];
    public int SignalLevel => !IsOnline ? 0 : LatencyMs switch
    {
        >= 0 and < 100 => 5, >= 100 and < 300 => 4, >= 300 and < 600 => 3, >= 600 and < 1000 => 2, _ => 1
    };
    public string DetailsLabel => string.Join("　", new[] { Version, Description }
        .Where(value => !string.IsNullOrWhiteSpace(value)));
    public string PlayerSamplesTooltip => PlayerSamples.IsDefaultOrEmpty
        ? ""
        : string.Join(Environment.NewLine, PlayerSamples);
    public bool HasServerFavicon => !string.IsNullOrWhiteSpace(FaviconDataUri);
}

public enum ModpackExportFormat
{
    ModrinthMrpack,
    CurseForgeZip,
    StandardArchive
}

public sealed record ModpackExportRequest(
    Guid InstanceId,
    ModpackExportFormat Format,
    string PackName,
    string PackVersion,
    string OutputPath,
    bool IncludeMods = true,
    bool IncludeConfigs = true,
    bool IncludeShaders = true,
    bool IncludeResourcePacks = true,
    string? Rules = null,
    bool DontCheckHostedAssets = false,
    bool ModrinthUploadMode = false,
    ImmutableArray<string> AdditionalFiles = default,
    bool IncludeLauncher = false,
    bool IncludeLauncherCustom = false);

public enum ServerJavaMode { Instance, System, Custom }

internal sealed record ServerFile(string RelativePath, string Title, long Size, DateTime WriteUtc, bool IsMod, bool ClientOnly);

public sealed record ServerBuildOptions(string Destination, int Port = 25565, int Players = 20,
    int MemoryMb = 4096, string Description = "A Minecraft Server", string? SaveFolder = null,
    bool IncludeMods = true, bool IncludeConfigs = false, ServerJavaMode JavaMode = ServerJavaMode.Instance,
    string? JavaPath = null, string? JvmArgs = null, string[]? ExcludedFiles = null, bool DetectClientMods = true);

public sealed record ServerBuildResult(string Directory, int ModsCopied, int ModsExcluded, ImmutableArray<string> Warnings);

public interface IInstanceContentService
{
    internal Task<ImmutableArray<ServerFile>> ServerFilesAsync(Guid id, CancellationToken ct, bool detectClientMods = false);
    Task<ServerBuildResult> BuildServerAsync(Guid instanceId, ServerBuildOptions options,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
    Task<ImmutableArray<ManualDownloadItem>> GetManualInstallersAsync(LoaderType type, string gameVersion, bool refresh = false, CancellationToken ct = default);
    internal Task SaveManualDownloadAsync(ManualDownloadItem item, string destination, IProgress<OperationProgress> progress, CancellationToken ct);
    Task<ImmutableArray<ModEntry>> PreviewModsAsync(Guid? instanceId, IReadOnlyList<string> paths, CancellationToken ct = default);
    Task<ImmutableArray<ModEntry>> GetModsAsync(Guid instanceId, CancellationToken ct = default);
    Task<ImmutableArray<EmbeddedModInfo>> GetEmbeddedModsAsync(string modFilePath, CancellationToken ct = default);
    Task<ImmutableArray<FabricApiVersionOption>> GetFabricApiVersionsAsync(string gameVersion, CancellationToken ct = default);
    Task DownloadModFileToInstanceAsync(string instanceDirectory, string downloadUrl, string fileName, CancellationToken ct = default, string? sha1 = null, long? size = null);
    Task SetModEnabledAsync(Guid instanceId, string filePath, bool enabled, CancellationToken ct = default);
    Task SetAllModsEnabledAsync(Guid instanceId, bool enabled, CancellationToken ct = default);
    Task DeleteModAsync(Guid instanceId, string filePath, CancellationToken ct = default);
    Task<ImmutableArray<ModEntry>> CheckModUpdatesAsync(Guid instanceId, CancellationToken ct = default);
    Task UpdateModAsync(Guid instanceId, ModEntry mod, CancellationToken ct = default);
    Task<int> UpdateBatchAsync(Guid instanceId, IReadOnlyList<ModEntry> targets, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
    Task<int> UpdateAllModsAsync(Guid instanceId, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
    Task<int> ImportLocalFilesAsync(Guid instanceId, IEnumerable<string> filePaths, CancellationToken ct = default, LocalFileImport? target = null);
    Task<PackPreview> PreviewPackAsync(string path, CancellationToken ct = default);
    Task<PackPreview> PreviewPackAsync(ResourceSearchItem pack, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
    Task<ImmutableArray<PackFile>> ResolvePackFilesAsync(ImmutableArray<PackFile> files, CancellationToken ct = default);
    internal Task<PackOrigin?> GetPackOriginAsync(Guid id, CancellationToken ct);
    internal Task<PackChanges?> MatchPackIndexAsync(Guid id, PackOrigin origin, ResourceSearchItem release,
        PackReadSession session, IProgress<OperationProgress>? progress, CancellationToken ct);
    internal Task<PackChanges> ComparePackAsync(Guid id, PackPreview preview, bool restore, IProgress<OperationProgress>? progress, CancellationToken ct, PackReadSession? session = null);
    internal Task ApplyPackAsync(PackChanges changes, IReadOnlySet<string> keep, bool bindOnly, IProgress<OperationProgress>? progress, CancellationToken ct);
    Task<GameInstance> InstallModpackAsync(string archivePath, string? overrideName = null, IProgress<OperationProgress>? progress = null, CancellationToken ct = default, string? minecraftRoot = null, ModpackProject? project = null, string? sourceFileId = null);
    Task<GameInstance> InstallMrpackAsync(string mrpackPath, string? overrideName = null, IProgress<OperationProgress>? progress = null, CancellationToken ct = default, string? minecraftRoot = null, ModpackProject? project = null);
    Task<GameInstance> InstallCurseForgeAsync(string archivePath, string? overrideName = null, IProgress<OperationProgress>? progress = null, CancellationToken ct = default, string? minecraftRoot = null, ModpackProject? project = null);
    Task<GameInstance> InstallMultiMcAsync(string archivePath, string? overrideName = null, IProgress<OperationProgress>? progress = null, CancellationToken ct = default, string? minecraftRoot = null, ModpackProject? project = null);
    Task OpenSubFolderAsync(Guid instanceId, string folderName, CancellationToken ct = default);
    Task OpenPathAsync(string path, CancellationToken ct = default);

    Task<ImmutableArray<LoaderComponentState>> GetComponentsAsync(Guid instanceId, CancellationToken ct = default);
    Task<ImmutableArray<string>> GetLoaderVersionsAsync(LoaderType type, string gameVersion, CancellationToken ct = default);
    async Task<ImmutableArray<LoaderVersionOption>> GetDetailedLoaderVersionsAsync(LoaderType type, string gameVersion, bool forceRefresh = false, CancellationToken ct = default)
    {
        var list = await GetLoaderVersionsAsync(type, gameVersion, ct).ConfigureAwait(false);
        return list.Select((v, idx) => new LoaderVersionOption(v, v, IsStable: true, IsRecommended: idx == 0, ChannelBadge: idx == 0 ? "推荐" : "稳定")).ToImmutableArray();
    }
    async Task<ImmutableArray<LoaderVersionOption>> GetCompanionModVersionsAsync(string companionKind, string gameVersion, bool forceRefresh = false, CancellationToken ct = default)
    {
        if (!string.Equals(companionKind, "fabric-api", StringComparison.OrdinalIgnoreCase))
            return ImmutableArray<LoaderVersionOption>.Empty;
        var list = await GetFabricApiVersionsAsync(gameVersion, ct).ConfigureAwait(false);
        return list.Select((x, idx) => new LoaderVersionOption(x.DisplayName, x.DisplayName, IsStable: true, IsRecommended: idx == 0, ChannelBadge: idx == 0 ? "推荐" : "正式版", DownloadUrl: x.DownloadUrl, FileName: x.FileName)).ToImmutableArray();
    }
    Task InstallOptiFineAsModAsync(string instanceDirectory, string gameVersion, string optiFineVersion, CancellationToken ct = default)
        => Task.CompletedTask;
    Task BindInstanceVersionProfileAsync(Guid instanceId, CancellationToken ct = default)
        => Task.CompletedTask;
    Task ResetInstanceToVanillaAsync(Guid instanceId, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
        => Task.CompletedTask;
    Task<ImmutableArray<InstalledCompanion>> GetInstalledCompanionsAsync(Guid instanceId, CancellationToken ct = default);
    internal Task ModifyReservedAsync(Downloads.InstanceModification change, Minecraft.GameInstallWorkspace.PathLease reservation,
        IProgress<OperationProgress> progress, CancellationToken ct);
    Task ModifyInstanceAsync(Guid instanceId, string gameVersion, ImmutableArray<LoaderInfo> loaders,
        ImmutableArray<Downloads.CompanionModDownload> companions, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
    Task ApplyComponentsAsync(Guid instanceId, ImmutableArray<LoaderInfo> selection,
        ImmutableArray<Downloads.CompanionModDownload> companions, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
    Task InstallOrUpdateComponentAsync(Guid instanceId, LoaderType type, string version, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
    Task<LoaderInfo> InstallLoaderInDirectoryAsync(string mcRoot, string gameVersion, LoaderType type, string version, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
    Task InstallOptiFineAsModAsync(string instanceDirectory, string gameVersion, string optiFineVersion, CancellationToken ct, bool useLiteLoaderSubfolder);
    Task<LoaderInfo> InstallLoaderForGameVersionAsync(string gameVersion, LoaderType type, string version, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);

    Task<ImmutableArray<WorldSaveEntry>> GetSavesAsync(Guid instanceId, CancellationToken ct = default);
    Task<ImmutableArray<WorldSaveEntry>> GetSaveTargetsAsync(Guid instanceId, CancellationToken ct = default);
    Task<string> ImportSaveFolderAsync(Guid instanceId, string folder, CancellationToken ct = default);
    Task<WorldSaveDetails> GetSaveDetailsAsync(Guid instanceId, string savePath, CancellationToken ct = default);
    Task<bool> ApplySaveChangesAsync(Guid instanceId, string savePath, WorldSaveChanges changes, CancellationToken ct = default);
    Task<string> ImportSaveArchiveAsync(Guid instanceId, string archivePath, string? overrideName = null, CancellationToken ct = default);
    Task<string> RenameSaveAsync(Guid instanceId, string savePath, string newName, CancellationToken ct = default) => Task.FromResult(savePath);
    Task<string> ExportSaveZipAsync(Guid instanceId, string savePath, string outputZipPath, CancellationToken ct = default) => Task.FromResult(outputZipPath);
    Task<string> BackupSaveAsync(Guid instanceId, string savePath, CancellationToken ct = default);
    Task<ImmutableArray<SaveBackupEntry>> GetSaveBackupsAsync(Guid instanceId, CancellationToken ct = default);
    Task RestoreSaveAsync(Guid instanceId, string backupPath, CancellationToken ct = default);
    Task DeleteSaveBackupAsync(Guid instanceId, string backupPath, CancellationToken ct = default) => Task.CompletedTask;
    Task DeleteSaveAsync(Guid instanceId, string savePath, CancellationToken ct = default);
    Task<ImmutableArray<DatapackEntry>> GetSaveDatapacksAsync(Guid instanceId, string savePath, CancellationToken ct = default)
        => Task.FromResult(ImmutableArray<DatapackEntry>.Empty);
    Task SetDatapackEnabledAsync(Guid instanceId, string datapackPath, bool enabled, CancellationToken ct = default)
        => Task.CompletedTask;
    Task DeleteDatapackAsync(Guid instanceId, string datapackPath, CancellationToken ct = default)
        => Task.CompletedTask;

    Task<ImmutableArray<InstanceResourceEntry>> GetResourcesAsync(Guid instanceId, InstanceResourceKind kind, CancellationToken ct = default, string? schematicFolder = null);
    Task<ImmutableArray<InstanceResourceEntry>> GetDatapackResourcesAsync(Guid instanceId, string savePath, CancellationToken ct = default);
    Task<int> ImportDatapacksAsync(Guid instanceId, string savePath, IEnumerable<string> files, CancellationToken ct = default);
    Task<ImmutableArray<InstanceResourceEntry>> CheckResourceUpdatesAsync(Guid instanceId, InstanceResourceKind kind,
        string? savePath = null, CancellationToken ct = default, string? schematicFolder = null);
    Task UpdateResourceAsync(Guid instanceId, InstanceResourceEntry resource, CancellationToken ct = default);
    Task SetResourceActiveAsync(Guid instanceId, InstanceResourceEntry resource, bool active, CancellationToken ct = default);
    Task DeleteResourceAsync(Guid instanceId, InstanceResourceEntry resource, CancellationToken ct = default);

    Task<ImmutableArray<ServerEntry>> GetServersAsync(Guid instanceId, CancellationToken ct = default);
    Task AddServerAsync(Guid instanceId, string name, string address, CancellationToken ct = default);
    Task UpdateServerAsync(Guid instanceId, string originalAddress, string newName, string newAddress, CancellationToken ct = default) => Task.CompletedTask;
    Task DeleteServerAsync(Guid instanceId, string address, CancellationToken ct = default);
    Task UpdateServerAsync(Guid instanceId, ServerEntry entry, string name, string address, CancellationToken ct = default);
    Task DeleteServerAsync(Guid instanceId, ServerEntry entry, CancellationToken ct = default);
    Task<ServerEntry> PingServerAsync(ServerEntry server, CancellationToken ct = default);

    Task<string> ExportModpackAsync(ModpackExportRequest request, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
}
