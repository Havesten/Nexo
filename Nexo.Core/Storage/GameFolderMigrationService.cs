using System.Text.Json;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Contracts.Launcher;

namespace Nexo.Core.Storage;

public sealed class GameFolderMigrationService : IGameFolderMigrationService
{
    private readonly IGlobalSettingsService _settings;
    private readonly IDiagnosticsService _diag;

    public GameFolderMigrationService(IGlobalSettingsService settings, IDiagnosticsService diag)
    {
        _settings = settings;
        _diag = diag;
    }

    private readonly SemaphoreSlim _migrationGate = new(1, 1);

    internal sealed record LegacySources(string? Origin, string[] Folders);

    internal static LegacySources FindLegacySources(IEnumerable<string> dataRoots, string executableDir, string officialDir, CancellationToken ct)
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? origin = null;

        void Add(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory)) return;
            try
            {
                var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
                if (Directory.Exists(Path.Combine(path, "versions"))) folders.Add(path);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { }
        }

        foreach (var root in dataRoots)
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(root)) continue;
            origin ??= root;
            Add(Path.Combine(root, ".minecraft"));
            foreach (var name in new[] { "config.v1.json", "config.json" })
            {
                var settings = new FileInfo(Path.Combine(root, name));
                if (!settings.Exists) continue;
                try
                {
                    if (settings.Length > 8 * 1024 * 1024) break;
                    using var file = settings.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var json = JsonDocument.Parse(file, new JsonDocumentOptions
                    {
                        AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip
                    });
                    if (json.RootElement.ValueKind == JsonValueKind.Object &&
                        json.RootElement.TryGetProperty("LaunchFolders", out var value) && value.ValueKind == JsonValueKind.String)
                    {
                        foreach (var item in value.GetString()!.Split('|', StringSplitOptions.RemoveEmptyEntries))
                        {
                            ct.ThrowIfCancellationRequested();
                            var separator = item.IndexOf('>');
                            if (separator <= 0) continue;
                            var path = item[(separator + 1)..].Trim();
                            Add(path.StartsWith('$') ? Path.Combine(executableDir, path[1..].TrimStart('\\', '/')) : path);
                        }
                    }
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
            }
        }
        Add(executableDir);
        try
        {
            foreach (var child in Directory.EnumerateDirectories(executableDir))
            {
                ct.ThrowIfCancellationRequested();
                Add(child);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Add(officialDir);
        return new(origin, [.. folders]);
    }

    private static Task<LegacySources> GetLegacySourcesAsync(CancellationToken ct) => NexoPaths.IsIsolated
        ? Task.FromResult(new LegacySources(null, []))
        : Task.Run(() => FindLegacySources(NexoPaths.LegacyCandidateRoots(), AppContext.BaseDirectory,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft"), ct), ct);

    public async Task<LegacyMigrationStatus> InspectLegacyInstallAsync(CancellationToken ct = default)
    {
        var sources = await GetLegacySourcesAsync(ct).ConfigureAwait(false);
        var legacyDir = sources.Origin ?? sources.Folders.FirstOrDefault();
        return new(legacyDir is not null, LauncherStore.Exists(NexoPaths.MigrationMarkerFile), legacyDir, sources.Folders.Length);
    }

    public async Task<LegacyMigrationResult> MigrateFromLegacyAsync(bool force = false, CancellationToken ct = default)
    {
        if (NexoPaths.IsIsolated) return new(true, 0, "独立数据目录不会自动读取其他启动器的数据。");
        await _migrationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!force && LauncherStore.Exists(NexoPaths.MigrationMarkerFile))
                return new(true, 0, "已检查过旧版游戏目录。");
            var sources = await GetLegacySourcesAsync(ct).ConfigureAwait(false);
            return await AssociateLegacyFoldersAsync(sources, ct).ConfigureAwait(false);
        }
        finally { _migrationGate.Release(); }
    }

    internal async Task<LegacyMigrationResult> AssociateLegacyFoldersAsync(LegacySources sources, CancellationToken ct)
    {
        var cfg = await _settings.GetAsync(ct).ConfigureAwait(false);
        var known = new HashSet<string>(cfg.Download.AlternateMinecraftDirectories ?? [], StringComparer.OrdinalIgnoreCase)
        {
            cfg.Download.DefaultMinecraftDirectory
        };
        var added = sources.Folders.Where(known.Add).ToArray();
        if (added.Length > 0)
        {
            await _settings.SaveAsync(cfg with
            {
                Download = cfg.Download with
                {
                    AlternateMinecraftDirectories = [.. cfg.Download.AlternateMinecraftDirectories ?? [], .. added]
                }
            }, ct).ConfigureAwait(false);
        }
        NexoPaths.EnsureAll();
        var marker = JsonSerializer.Serialize(new { migratedAt = DateTimeOffset.Now, importedFolders = added.Length });
        await LauncherStore.WriteAsync(NexoPaths.MigrationMarkerFile, marker, ct).ConfigureAwait(false);
        var summary = added.Length > 0 ? $"已关联 {added.Length} 个游戏目录，可在启动页切换。" : "没有需要新增的游戏目录。";
        _diag.Record("INFO", "Migration", summary);
        return new(true, added.Length, summary);
    }
}
