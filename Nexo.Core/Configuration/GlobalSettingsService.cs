using System.Text.Json;
using System.Text.Json.Serialization;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Storage;

namespace Nexo.Core.Configuration;

public sealed partial class GlobalSettingsService : IGlobalSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly SemaphoreSlim _lock = new(1, 1);
    private GlobalSettings? _cached;

    public event Action<GlobalSettings>? SettingsChanged;

    public async Task<GlobalSettings> GetAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try { return await GetUnlockedAsync(ct).ConfigureAwait(false); }
        finally { _lock.Release(); }
    }

    private async Task<GlobalSettings> GetUnlockedAsync(CancellationToken ct)
    {
        if (_cached is not null) return _cached;
        NexoPaths.EnsureAll();
        if (LauncherStore.Exists(NexoPaths.SettingsFile))
        {
            try
            {
                var json = await LauncherStore.ReadAsync(NexoPaths.SettingsFile, ct).ConfigureAwait(false);
                var parsed = Normalize(DeserializeLocal(json, out var migrate));
                if (migrate) await PersistUnlockedAsync(parsed, ct).ConfigureAwait(false);
                return _cached = parsed;
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("启动器设置损坏，已保留原数据。", ex);
            }
        }
        var defaults = GlobalSettings.CreateDefault(NexoPaths.DefaultMinecraftDirectory);
        await PersistUnlockedAsync(defaults, ct).ConfigureAwait(false);
        return _cached = defaults;
    }

    public async Task SaveAsync(GlobalSettings settings, CancellationToken ct = default)
    {
        var normalized = Normalize(settings);
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await PersistUnlockedAsync(normalized, ct).ConfigureAwait(false);
            _cached = normalized;
        }
        finally
        {
            _lock.Release();
        }
        SettingsChanged?.Invoke(normalized);
    }

    public async Task<GlobalSettings> UpdateAsync(Func<GlobalSettings, GlobalSettings> change, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        GlobalSettings updated;
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await GetUnlockedAsync(ct).ConfigureAwait(false);
            var next = change(current);
            if (next == current) return current;
            updated = Normalize(next);
            await PersistUnlockedAsync(updated, ct).ConfigureAwait(false);
            _cached = updated;
        }
        finally { _lock.Release(); }
        SettingsChanged?.Invoke(updated);
        return updated;
    }

    public Task<GlobalSettings> ResetCategoryAsync(string category, CancellationToken ct = default)
    {
        var defaults = GlobalSettings.CreateDefault(NexoPaths.DefaultMinecraftDirectory);
        return UpdateAsync(current => category switch
        {
            "g_launch" => current with { Launch = defaults.Launch },
            "g_manage" => current with
            {
                Download = defaults.Download with
                {
                    SkipFileReuse = current.Download.SkipFileReuse,
                    SourceStrategy = current.Download.SourceStrategy,
                    PinnedSourceId = current.Download.PinnedSourceId,
                    FileSource = current.Download.FileSource,
                    VersionListSource = current.Download.VersionListSource,
                    CommunitySource = current.Download.CommunitySource,
                    DefaultMinecraftDirectory = current.Download.DefaultMinecraftDirectory,
                    AlternateMinecraftDirectories = current.Download.AlternateMinecraftDirectories,
                    ActiveFolderIndex = current.Download.ActiveFolderIndex,
                    FolderAliases = current.Download.FolderAliases
                }
            },
            "g_source" => current with
            {
                Network = current.Network with { UseDownloadNodes = false, DownloadNodes = null },
                Download = current.Download with
                {
                    SourceStrategy = defaults.Download.SourceStrategy,
                    PinnedSourceId = defaults.Download.PinnedSourceId,
                    FileSource = defaults.Download.FileSource,
                    VersionListSource = defaults.Download.VersionListSource,
                    CommunitySource = defaults.Download.CommunitySource
                }
            },
            "g_ui" => current with { Appearance = defaults.Appearance },
            "g_lang" => current with { Language = defaults.Language, FormatCulture = defaults.FormatCulture },
            "g_misc" => current with
            {
                Network = defaults.Network with
                {
                    UseDownloadNodes = current.Network.UseDownloadNodes, DownloadNodes = current.Network.DownloadNodes
                },
                MaxGameLog = defaults.MaxGameLog,
                Download = current.Download with { SkipFileReuse = defaults.Download.SkipFileReuse },
                Appearance = current.Appearance with { AnimationTick = null, Animation = defaults.Appearance.Animation }
            },
            "g_migration" => current with { Compatibility = defaults.Compatibility },
            _ => current
        }, ct);
    }

    private async Task<CleanupPlan> GetCachePlanAsync(CancellationToken ct)
    {
        var settings = await GetAsync(ct).ConfigureAwait(false);
        return await LauncherCleanup.InspectCacheAsync(settings.Download, ct).ConfigureAwait(false);
    }

    public async Task<long> GetCacheSizeBytesAsync(CancellationToken ct = default) =>
        (await GetCachePlanAsync(ct).ConfigureAwait(false)).Bytes;

    public async Task ClearCacheAsync(CancellationToken ct = default)
    {
        var plan = await GetCachePlanAsync(ct).ConfigureAwait(false);
        await plan.ExecuteAsync(ct).ConfigureAwait(false);
    }

    internal static GlobalSettings Normalize(GlobalSettings s)
    {
        if (s.Download is null || s.Launch is null || s.Network is null || s.Appearance is null || s.Compatibility is null)
            throw new JsonException("设置文件内容不完整。");
        var mcDir = string.IsNullOrWhiteSpace(s.Download.DefaultMinecraftDirectory)
            ? NexoPaths.DefaultMinecraftDirectory
            : NexoPaths.NormalizeMinecraftRoot(s.Download.DefaultMinecraftDirectory);
        var otherRoots = (s.Download.AlternateMinecraftDirectories ?? [])
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(NexoPaths.NormalizeMinecraftRoot)
            .Where(path => !path.Equals(mcDir, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        Dictionary<string, string>? aliases = null;
        if (s.Download.FolderAliases is { Count: > 0 } supplied)
        {
            var allowed = otherRoots.Prepend(mcDir).ToHashSet(MinecraftFolders.Comparer);
            foreach (var (path, name) in supplied)
                if (allowed.Contains(path) && MinecraftFolders.ValidName(name?.Trim()))
                    (aliases ??= new(MinecraftFolders.Comparer))[path] = name!.Trim();
        }
        var threads = Math.Clamp(s.Download.MaxConcurrentThreads, 1, 256);
        return s with
        {
            Launch = s.Launch with
            {
                DefaultJvmPrefixArgs = s.Launch.DefaultJvmPrefixArgs ?? "",
                DefaultGameSuffixArgs = s.Launch.DefaultGameSuffixArgs ?? "",
                PreLaunchCommand = s.Launch.PreLaunchCommand ?? "",
                DefaultCustomInfo = s.Launch.DefaultCustomInfo ?? "",
                DefaultWindowTitle = s.Launch.DefaultWindowTitle ?? ""
            },
            Download = s.Download with
            {
                PinnedSourceId = s.Download.PinnedSourceId is "bmclapi" or "official" or "modrinth" ? s.Download.PinnedSourceId : null,
                MaxConcurrentThreads = threads,
                FileConnectionLimit = Math.Clamp(s.Download.FileConnectionLimit, 1, 8),
                FileSource = s.Download.FileSource is >= 0 and <= 3 ? s.Download.FileSource : 1,
                VersionListSource = s.Download.VersionListSource is >= 0 and <= 3 ? s.Download.VersionListSource : 1,
                CommunitySource = s.Download.CommunitySource is >= 0 and <= 3 ? s.Download.CommunitySource : 0,
                HttpMode = s.Download.HttpMode is >= 0 and <= 2 ? s.Download.HttpMode : 0,
                FileNameFormat = s.Download.FileNameFormat is >= 0 and <= 4 ? s.Download.FileNameFormat : 1,
                QuickDownloadBehavior = s.Download.QuickDownloadBehavior is >= 0 and <= 3 ? s.Download.QuickDownloadBehavior : 0,
                ModNameStyle = s.Download.ModNameStyle == 1 ? 1 : 0,
                BandwidthLimitKbps = Math.Clamp(s.Download.BandwidthLimitKbps, 0, 65_536),
                DefaultMinecraftDirectory = mcDir,
                AlternateMinecraftDirectories = otherRoots.Length == 0 ? null : otherRoots,
                ActiveFolderIndex = Math.Clamp(s.Download.ActiveFolderIndex, 0, otherRoots.Length),
                FolderAliases = aliases
            },
            Appearance = s.Appearance with
            {
                WindowOpacity = Math.Clamp(s.Appearance.WindowOpacity, 0, 600),
                LauncherTitleMode = s.Appearance.LauncherTitleMode is >= 0 and <= 3 ? s.Appearance.LauncherTitleMode : 1,
                LauncherTitleText = AppearanceSettings.SingleLineTitle(s.Appearance.LauncherTitleText),
                FontFamily = AppearanceSettings.LocalFont(s.Appearance.FontFamily),
                MotdFontFamily = AppearanceSettings.LocalFont(s.Appearance.MotdFontFamily),
                AnimationTick = s.Appearance.AnimationTick is >= 0 and <= 30 ? s.Appearance.AnimationTick : null,
                Animation = s.Appearance.EffectiveAnimationTick switch
                {
                    30 => AnimationSpeed.Reduced,
                    > 9 => AnimationSpeed.Fast,
                    _ => AnimationSpeed.Normal
                },
                BackgroundMode = s.Appearance.BackgroundMode is >= 0 and <= 8 ? s.Appearance.BackgroundMode : 0,
                BackgroundBlur = Math.Clamp(s.Appearance.BackgroundBlur, 0, 40),
                HiddenHomeModules = s.Appearance.HiddenHomeModules & HomeModule.All,
                HomeOrder = HomePreferences.SafeOrder(s.Appearance.HomeOrder),
                CustomBackgroundOpacity = Math.Clamp(s.Appearance.CustomBackgroundOpacity, 0d, 1d)
            },
            MaxGameLog = Math.Clamp(s.MaxGameLog, 0, 29),
            Network = Download.OfficialDownloadNodes.Normalize(NormalizeProxy(s.Network)),
            Language = LauncherLanguage.Normalize(s.Language),
            FormatCulture = LauncherLanguage.NormalizeFormat(s.FormatCulture)
        };
    }

    private static async Task PersistUnlockedAsync(GlobalSettings settings, CancellationToken ct)
    {
        NexoPaths.EnsureAll();
        await LauncherStore.WriteAsync(NexoPaths.SettingsFile, SerializeLocal(settings), ct).ConfigureAwait(false);
    }
}
