using System.Collections.Immutable;

namespace Nexo.Core.Contracts.Launcher;

public sealed record LegacyMigrationStatus(
    bool LegacyDetected,
    bool AlreadyMigrated,
    string? LegacyDataDirectory,
    int DiscoveredLegacyGameFolders);

public sealed record LegacyMigrationResult(
    bool Success,
    int GameFoldersImported,
    string Summary);

public sealed record LogEntry(
    DateTimeOffset Timestamp,
    string Level,
    string Category,
    string Message);

public interface IGameFolderMigrationService
{
    Task<LegacyMigrationStatus> InspectLegacyInstallAsync(CancellationToken ct = default);
    Task<LegacyMigrationResult> MigrateFromLegacyAsync(bool force = false, CancellationToken ct = default);
}

public sealed record LauncherLogFile(string Path, DateTimeOffset Modified, long Size, bool IsCurrent)
{
    public string Name => System.IO.Path.GetFileName(Path);
    public string Title => IsCurrent ? $"{Name} （本次启动）" : Name;
    public string Summary => $"{Modified.LocalDateTime:yyyy-MM-dd HH:mm:ss}（{Size / 1024d:0.#} KB）";
}

public interface IDiagnosticsService
{
    Task<ImmutableArray<LauncherLogFile>> GetLauncherLogsAsync(CancellationToken ct = default);
    Task<string> ExportLauncherLogsAsync(string outputZipPath, bool includeHistory, CancellationToken ct = default);
    Task<int> ClearLauncherLogsAsync(IReadOnlyCollection<LauncherLogFile> files, CancellationToken ct = default);
    Task<ImmutableArray<LogEntry>> GetRecentLogsAsync(int maxCount = 200, CancellationToken ct = default);
    void Record(string level, string category, string message);
    Task<string> ExportDiagnosticBundleAsync(string outputZipPath, CancellationToken ct = default);
    Task<string> ExportDiagnosticBundleAsync(
        string outputZipPath,
        string? instanceDirectory,
        string? instanceSummary,
        string? crashSummaryText,
        CancellationToken ct = default)
        => ExportDiagnosticBundleAsync(outputZipPath, ct);
    string GetLogsDirectory();
}
