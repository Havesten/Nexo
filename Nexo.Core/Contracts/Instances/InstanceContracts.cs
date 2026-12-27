using System.Collections.Immutable;
using Nexo.Core.Contracts.Common;

namespace Nexo.Core.Contracts.Instances;

public enum LoaderType
{
    Vanilla,
    Forge,
    NeoForge,
    Fabric,
    Quilt,
    OptiFine,
    Cleanroom,
    LiteLoader,
    LegacyFabric,
    LabyMod
}

public sealed record LoaderInfo(LoaderType Type, string Version);

public enum GameProcessState
{
    Preparing,
    CheckingFiles,
    Downloading,
    Starting,
    Running,
    Exited,
    Crashed,
    Cancelled,
    Failed
}

public enum InstanceCategory
{
    Automatic, Hidden, Modded, Regular, LessUsed, AprilFools, Error
}

public sealed record ModpackProject(string Source, string Id, string? Title = null)
{
    internal static ModpackProject? From(string? source, string? id, string? title = null)
    {
        if (string.IsNullOrWhiteSpace(id) || !Download.ResourceProjectLink.ValidIdentifier(id)) return null;
        var numeric = id.All(char.IsAsciiDigit);
        var provider = source?.Trim().ToLowerInvariant() switch
        {
            "modrinth" => "Modrinth",
            "curseforge" when numeric => "CurseForge",
            null or "" => numeric ? "CurseForge" : "Modrinth",
            _ => null
        };
        return provider is null ? null : new(provider, id, Label(title));
    }

    internal static string? Label(string? value) => string.IsNullOrWhiteSpace(value) ? null :
        string.Concat(value.Take(160).Where(c => !char.IsControl(c))).Trim();
}

public sealed record GameInstance(
    Guid Id,
    string Name,
    string GameVersion,
    string Directory,
    string? Group,
    bool IsFavorite,
    DateTimeOffset? LastPlayed,
    TimeSpan TotalPlayTime,
    ImmutableArray<LoaderInfo> Loaders,
    int ModCount = 0,
    int SaveCount = 0,
    string? SummaryNote = null)
{
    // Directory is the version's permanent identity. Shared saves and mods follow isolation.
    public bool Discovered { get; init; }
    public bool HasVersionFile { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ProfileError { get; init; }
    public InstanceCategory Category { get; init; }
    public string? Icon { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsHidden => Category == InstanceCategory.Hidden;
    [System.Text.Json.Serialization.JsonIgnore]
    public InstanceCategory EffectiveCategory { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTimeOffset ReleasedAt { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? VersionKind { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool SupportsMods => HasModLoader || Category == InstanceCategory.Modded;
    public long LaunchCount { get; init; }
    public ModpackProject? Modpack { get; init; }
    public string? ModpackVersion { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SharedDirectory { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string GameDirectory => SharedDirectory ?? Directory;

    public string MinecraftRoot(string fallback)
    {
        var parent = System.IO.Directory.GetParent(Path.TrimEndingDirectorySeparator(Directory));
        return parent?.Name.Equals("versions", StringComparison.OrdinalIgnoreCase) == true
            ? parent.Parent?.FullName ?? fallback : fallback;
    }

    public bool HasModLoader => !Loaders.IsDefaultOrEmpty
        && Loaders.Any(x => x.Type is not (LoaderType.Vanilla or LoaderType.OptiFine));

    public string VersionAndLoadersSummary
    {
        get
        {
            if (!string.IsNullOrEmpty(ProfileError)) return ProfileError;
            if (Loaders.IsDefaultOrEmpty) return GameVersion;
            var extras = Loaders
                .Where(x => x.Type != LoaderType.Vanilla)
                .Select(x => x.Type switch
                {
                    LoaderType.LegacyFabric => "Legacy Fabric",
                    _ => x.Type.ToString()
                })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return extras.Length == 0
                ? $"{GameVersion} 原版"
                : $"{GameVersion} {string.Join(" + ", extras)}";
        }
    }
}

public sealed record InstanceQuery(
    string? Search = null,
    string? Group = null,
    bool FavoritesOnly = false,
    string? MinecraftDirectory = null,
    bool HiddenOnly = false,
    InstanceCategory? Category = null,
    bool IncludeHidden = false);

public sealed record CreateInstanceRequest(
    string Name,
    string GameVersion,
    string? Directory,
    ImmutableArray<LoaderInfo> Loaders);

public sealed record LauncherWindowMetrics(int Width, int Height, double DpiScale);

public sealed record LaunchRequest(
    Guid InstanceId,
    Guid AccountId,
    string? ServerAddress = null,
    string? WorldName = null,
    bool UseAutomaticJavaOnce = false,
    LauncherWindowMetrics? LauncherWindow = null);

public sealed record GameLogSession(Guid SessionId, Guid InstanceId, string Name, int ProcessId,
    DateTimeOffset StartedAt, bool CanCaptureThreads)
{
    public string Label => $"{Name}（{StartedAt.LocalDateTime:T} 启动，PID {ProcessId}）";
}

public readonly record struct GameLogEntry(GameLogSession Session, string Text, bool Finished = false);

public sealed record GameProcessInfo(
    Guid SessionId,
    Guid InstanceId,
    int? ProcessId,
    GameProcessState State,
    DateTimeOffset StartedAt,
    int? ExitCode = null,
    string? Message = null)
{
    public long? LaunchCount { get; init; }
}

public sealed record CrashAnalysis(
    string Summary,
    ImmutableArray<string> Causes,
    ImmutableArray<string> Suggestions,
    ImmutableArray<string> RelatedMods);

public enum IsolationMode
{
    FollowGlobal,
    Enabled,
    Disabled
}

public enum MemoryAllocationMode
{
    FollowGlobal,
    Auto,
    Custom
}

public enum WindowResolutionMode
{
    Default,
    Maximized,
    Fullscreen,
    Custom,
    Launcher
}

public sealed record ImportedLaunchOptions(string? JvmArguments, string? GameArguments, string? PreLaunchCommand);

public sealed record GamePatch(string Name, string GameVersion, string Sha256);

public sealed record GameFixOptions(bool ChineseInput = false, bool ProtectLog4j = false,
    string? Skin = null, string? Cape = null, bool Slim = false, bool OnlyMissing = false);

public sealed record VersionSetup(
    IsolationMode Isolation = IsolationMode.FollowGlobal,
    string? JavaExecutablePath = null,
    string? WindowTitle = null,
    WindowResolutionMode WindowMode = WindowResolutionMode.Default,
    int WindowWidth = 854,
    int WindowHeight = 480,
    string? CustomVersionInfo = null,
    MemoryAllocationMode MemoryMode = MemoryAllocationMode.FollowGlobal,
    int MaxMemoryMb = 3072,
    int? InitialMemoryMb = null,
    string? AutoJoinServer = null,
    string? Renderer = null,
    string? JvmPrefixArgs = null,
    string? GameSuffixArgs = null,
    string? ExtraClasspath = null,
    string? PreLaunchCommand = null,
    bool WaitPreLaunchCommand = true,
    bool DisableFileVerification = false,
    bool IgnoreJavaCompatibility = false,
    bool DisableModUpdateCheck = false,
    bool UseDebugLog4j = false,
    ImportedLaunchOptions? PendingImport = null,
    bool DisableJavaWrapper = false,
    bool DisableLegacyFix = false,
    bool DisableLwjglUnsafeAgent = false,
    bool KeepOriginalWindowTitle = false,
    GamePatch? CorePatch = null,
    GameFixOptions? GameFixes = null,
    Content.ServerBuildOptions? ServerOptions = null,
    Settings.HomePreferences? Home = null);

public sealed record MemorySnapshot(
    long TotalBytes,
    long SystemUsedBytes,
    long RecommendedGameBytes)
{
    public double TotalGb => TotalBytes / (1024d * 1024d * 1024d);
    public double SystemUsedGb => SystemUsedBytes / (1024d * 1024d * 1024d);
    public double RecommendedGameGb => RecommendedGameBytes / (1024d * 1024d * 1024d);
}

public interface IInstanceService
{
    Task<ImmutableArray<GameInstance>> QueryAsync(InstanceQuery query, CancellationToken ct = default);
    Task<GameInstance?> GetAsync(Guid id, CancellationToken ct = default);
    Task<GameInstance?> GetForContentAsync(Guid id, CancellationToken ct = default);
    Task<GameInstance> CreateAsync(CreateInstanceRequest request, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
    Task<GameInstance> CommitInstallationAsync(GameInstance staged, string targetDirectory, bool forceIsolation, CancellationToken ct = default, VersionSetup? initialSetup = null);
    Task RenameAsync(Guid id, string name, CancellationToken ct = default);
    Task SetGroupAsync(Guid id, string? group, CancellationToken ct = default);
    Task SetCategoryAsync(Guid id, InstanceCategory category, CancellationToken ct = default);
    Task SetDisplayAsync(Guid id, InstanceCategory category, string? icon, CancellationToken ct = default);
    Task SetFavoriteAsync(Guid id, bool favorite, CancellationToken ct = default);
    Task SetSummaryNoteAsync(Guid id, string? note, CancellationToken ct = default);
    Task UpdateLoadersAsync(Guid id, ImmutableArray<LoaderInfo> loaders, CancellationToken ct = default);
    Task<GamePatch?> SetGamePatchAsync(GameInstance instance, string? source, CancellationToken ct = default);
    internal IDisposable UseForDownload(Guid id);
    internal Task<GameInstance> GetDownloadTargetAsync(Guid id, CancellationToken ct);
    internal Task<IDisposable> BeginMaintenanceAsync(GameInstance game, CancellationToken ct);
    internal Task ValidateEditAsync(GameInstance current, CancellationToken ct);
    internal Task CommitEditAsync(GameInstance current, GameInstance prepared, Minecraft.GameInstallWorkspace workspace, CancellationToken ct);
    Task<GameInstance> DuplicateAsync(Guid id, string? newName = null, CancellationToken ct = default);
    Task DeleteAsync(Guid id, bool deleteFiles, CancellationToken ct = default);
    Task<string> MigrateMinecraftDirectoryAsync(string source, string destination, IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default);
    Task RecycleMinecraftDirectoryAsync(string path, CancellationToken ct = default);
    Task RepairAsync(Guid id, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
    Task<string> ExportLaunchScriptAsync(Guid instanceId, Guid accountId, string outputPath, CancellationToken ct = default);
    Task OpenDirectoryAsync(Guid id, CancellationToken ct = default);
    Task<GameProcessInfo> LaunchAsync(LaunchRequest request, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
    Task StopAsync(Guid sessionId, CancellationToken ct = default);
    Task<CrashAnalysis> AnalyzeCrashAsync(Guid sessionId, CancellationToken ct = default);
    IAsyncEnumerable<GameProcessInfo> WatchProcessesAsync(CancellationToken ct = default);
    IAsyncEnumerable<string> WatchGameLogsAsync(CancellationToken ct = default);
    IAsyncEnumerable<GameLogEntry> WatchGameLogEntriesAsync(CancellationToken ct = default);
    Task<string> CaptureGameThreadsAsync(Guid sessionId, CancellationToken ct = default);
}

public interface IVersionSetupService
{
    Task<VersionSetup> GetAsync(Guid instanceId, CancellationToken ct = default);
    Task SaveAsync(Guid instanceId, VersionSetup setup, CancellationToken ct = default);
    Task<VersionSetup> UpdateAsync(Guid instanceId, Func<VersionSetup, VersionSetup> change, CancellationToken ct = default);
    Task ResetAsync(Guid instanceId, CancellationToken ct = default);
    Task<MemorySnapshot> GetMemorySnapshotAsync(CancellationToken ct = default);
}
