using Nexo.Core.Contracts.Instances;

namespace Nexo.Core.Contracts.Settings;

public enum ThemePreference
{
    Light,
    Dark,
    System
}

public enum AccentTint
{
    Graphite,
    Pine,
    Ocean
}

public enum AnimationSpeed
{
    Fast,
    Normal,
    Reduced
}

public enum PostLaunchAction
{
    MinimizeToTray,
    MinimizeToTaskbar,
    KeepVisible,
    HideAndExit,
    ExitImmediately
}

public enum ProxyMode
{
    System,
    Direct,
    Custom
}

public sealed record GlobalLaunchSettings(
    IsolationMode DefaultIsolation = IsolationMode.Enabled,
    WindowResolutionMode DefaultWindowMode = WindowResolutionMode.Default,
    int DefaultWindowWidth = 854,
    int DefaultWindowHeight = 480,
    string DefaultWindowTitle = "玩家：{user} 登录方式：{login} 版本：{version} 时间：{date} {time}",
    string DefaultCustomInfo = "",
    PostLaunchAction PostLaunchAction = PostLaunchAction.KeepVisible,
    MemoryAllocationMode DefaultMemoryMode = MemoryAllocationMode.Auto,
    int DefaultMaxMemoryMb = 3072,
    string DefaultJvmPrefixArgs = "-XX:+UseG1GC -XX:-UseAdaptiveSizePolicy -XX:-OmitStackTraceInFastThrow -Djdk.lang.Process.allowAmbiguousCommands=true -Dfml.ignoreInvalidMinecraftCertificates=True -Dfml.ignorePatchDiscrepancies=True -Dlog4j2.formatMsgNoLookups=true",
    string DefaultGameSuffixArgs = "",
    string ProcessPriority = "Normal",
    string IsolationPolicy = "All",
    string PreferredIpStack = "JavaDefault",
    int DefaultInitialMemoryMb = 0,
    bool LockMemory = false,
    string? Renderer = null,
    string PreLaunchCommand = "",
    bool WaitPreLaunchCommand = true,
    bool UseJavaExe = false,
    bool DisableCrashAnalysis = false,
    bool DisableJavaWrapper = true,
    bool DisableLegacyFix = false,
    bool DisableLwjglUnsafeAgent = false,
    bool SetGpuPreference = true,
    bool SuppressNonAsciiPathWarning = false,
    GameFixOptions? GameFixes = null);

public sealed record DownloadSettings(
    int MaxConcurrentThreads = 64,
    int BandwidthLimitKbps = 0,
    string SourceStrategy = "Auto",
    string? PinnedSourceId = null,
    bool PreferChineseModNames = true,
    string DefaultMinecraftDirectory = "",
    string[]? AlternateMinecraftDirectories = null,
    bool AutoChangeLanguage = true,
    bool AutoSelectInstance = true,
    int FileNameFormat = 1,
    int ModNameStyle = 0,
    int QuickDownloadBehavior = 0,
    bool HideQuilt = true,
    bool AutoInstallDependencies = true,
    bool ReadClipboard = false,
    bool ReleaseNotice = false,
    bool SnapshotNotice = false,
    int FileConnectionLimit = 8,
    int FileSource = 1,
    int VersionListSource = 1,
    int CommunitySource = 0,
    int HttpMode = 0,
    bool FixAuthlib = true,
    bool SkipFileReuse = false,
    int ActiveFolderIndex = 0,
    Dictionary<string, string>? FolderAliases = null)
{
    internal static int SpeedAtStep(int step) => step switch
    {
        <= 14 => (int)Math.Round((step + 1) * 102.4d),
        <= 31 => (step - 11) * 512,
        <= 41 => (step - 21) * 1024,
        _ => 0
    };
}

[Flags]
public enum HomeModule
{
    None = 0,
    Actions = 1 << 0,
    Tools = 1 << 1,
    Memory = 1 << 2,
    Mods = 1 << 3,
    Saves = 1 << 4,
    Details = 1 << 5,
    Folders = 1 << 6,
    Worlds = 1 << 8,
    Servers = 1 << 9,
    All = Actions | Tools | Memory | Mods | Saves | Details | Folders | Worlds | Servers
}

public sealed record HomePreferences(HomeModule Hidden = HomeModule.None, string Order = HomePreferences.DefaultOrder)
{
    // Stable identifiers for recent play, tools, statistics and version details.
    public const string DefaultOrder = "RTSD";
    public static string SafeOrder(string? value) => value is { Length: 4 } && DefaultOrder.All(value.Contains)
        ? value : DefaultOrder;
}

public sealed record AppearanceSettings(
    ThemePreference Theme = ThemePreference.Light,
    AccentTint Accent = AccentTint.Ocean,
    AnimationSpeed Animation = AnimationSpeed.Normal,
    string FontFamily = "System",
    string? CustomBackgroundPath = null,
    double CustomBackgroundOpacity = 0.22,
    HomeModule HiddenHomeModules = HomeModule.None,
    bool ShowStartupLogo = true,
    bool LockWindowSize = false,
    bool ShowLaunchingHint = true,
    int BackgroundMode = 0,
    int BackgroundBlur = 0,
    bool PauseVideoInGame = true,
    int? AnimationTick = null,
    int WindowOpacity = 600,
    string MotdFontFamily = "System",
    int LauncherTitleMode = 1,
    string LauncherTitleText = "",
    bool LeftAlignToolbar = false,
    bool LowLoadMode = false,
    string HomeOrder = HomePreferences.DefaultOrder,
    bool Monochrome = false)
{
    public static string SingleLineTitle(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var result = string.Concat(text.Where(c => !char.IsControl(c)).Take(100));
        return result.Length > 0 && char.IsHighSurrogate(result[^1]) ? result[..^1] : result;
    }

    public static string LocalFont(string? name)
    {
        var font = name?.Trim();
        return font is { Length: > 0 and <= 120 } && !font.Any(char.IsControl) &&
            font.IndexOfAny([':', '/', '\\', '#', ',', '?', '%', '@']) < 0 ? font : "System";
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public int EffectiveAnimationTick => AnimationTick is >= 0 and <= 30 ? AnimationTick.Value : Animation switch
    {
        AnimationSpeed.Fast => 14,
        AnimationSpeed.Reduced => 30,
        _ => 9
    };
}

public sealed record DownloadNodePin(string Host, string? IPv4, string? IPv6);

public sealed record NetworkSettings(
    ProxyMode ProxyMode = ProxyMode.System,
    string? ProxyAddress = null,
    bool EnableDoH = true,
    bool EnableDebugLogging = false,
    string? ProxyUsername = null,
    string? ProxyPassword = null,
    bool DisableHardwareAcceleration = false,
    bool AddRandomDelay = false,
    bool UseDownloadNodes = false,
    DownloadNodePin[]? DownloadNodes = null);

public sealed record CompatibilitySettings(bool AutoMigrateLegacyOnFirstRun = true);

public sealed record GlobalSettings(
    GlobalLaunchSettings Launch,
    DownloadSettings Download,
    AppearanceSettings Appearance,
    string Language,
    NetworkSettings Network,
    CompatibilitySettings Compatibility,
    string FormatCulture = "auto",
    int MaxGameLog = 13)
{
    public static GlobalSettings CreateDefault(string defaultMcDir = "") => new(
        new GlobalLaunchSettings(),
        new DownloadSettings(DefaultMinecraftDirectory: defaultMcDir),
        new AppearanceSettings(),
        "auto",
        new NetworkSettings(),
        new CompatibilitySettings());
}

public interface IGlobalSettingsService
{
    event Action<GlobalSettings>? SettingsChanged;
    Task<GlobalSettings> GetAsync(CancellationToken ct = default);
    Task SaveAsync(GlobalSettings settings, CancellationToken ct = default);
    Task<GlobalSettings> UpdateAsync(Func<GlobalSettings, GlobalSettings> change, CancellationToken ct = default);
    Task<GlobalSettings> ResetCategoryAsync(string category, CancellationToken ct = default);
    Task<long> GetCacheSizeBytesAsync(CancellationToken ct = default);
    Task ClearCacheAsync(CancellationToken ct = default);
}
