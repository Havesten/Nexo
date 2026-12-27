using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Storage;

internal sealed partial class LegacyLauncherImport
{
    // Use the old slider scales and enum values. Do not import commands or accept terms on the user's behalf.
    private GlobalSettings ConvertSettings(GlobalSettings defaults)
    {
        var isolation = Number("LaunchArgumentIndieV2", 4);
        var max = VersionSetupService.TickToMemoryMb(Number("LaunchRamCustom", 15));
        var initial = Number("LaunchRamCustomInitial");
        var launch = defaults.Launch with
        {
            DefaultIsolation = isolation == 0 ? IsolationMode.Disabled : IsolationMode.Enabled,
            IsolationPolicy = isolation switch
            {
                0 => "Disabled", 1 => "ModdedOnly", 2 => "NonRelease", 3 => "ModdedAndNonRelease", _ => "All"
            },
            DefaultMemoryMode = Number("LaunchRamType") == 1 ? MemoryAllocationMode.Custom : MemoryAllocationMode.Auto,
            DefaultMaxMemoryMb = max,
            DefaultInitialMemoryMb = initial > 0 ? Math.Min(max, VersionSetupService.TickToMemoryMb(initial)) : 0,
            DefaultWindowTitle = Val("LaunchArgumentTitle", defaults.Launch.DefaultWindowTitle),
            DefaultCustomInfo = Val("LaunchArgumentInfo"),
            DefaultWindowWidth = Math.Clamp(Number("LaunchArgumentWindowWidth", 854), 100, 32768),
            DefaultWindowHeight = Math.Clamp(Number("LaunchArgumentWindowHeight", 480), 100, 32768),
            DefaultWindowMode = Val("LaunchArgumentWindowType").ToLowerInvariant() switch
            {
                "0" or "fullscreen" => WindowResolutionMode.Fullscreen, "2" or "launcher" => WindowResolutionMode.Launcher,
                "3" or "custom" => WindowResolutionMode.Custom, "4" or "maximized" => WindowResolutionMode.Maximized,
                _ => WindowResolutionMode.Default
            },
            PostLaunchAction = Val("LaunchArgumentVisible").ToLowerInvariant() switch
            {
                "0" or "exitimmediately" => PostLaunchAction.ExitImmediately,
                "2" or "hideandexit" => PostLaunchAction.HideAndExit,
                "3" or "hideandreopen" => PostLaunchAction.MinimizeToTray,
                "4" or "minimizeandreopen" => PostLaunchAction.MinimizeToTaskbar,
                _ => PostLaunchAction.KeepVisible
            },
            ProcessPriority = Val("LaunchArgumentPriority").ToLowerInvariant() switch
            {
                "0" or "abovenormal" => "AboveNormal", "2" or "belownormal" => "BelowNormal",
                "3" or "high" => "High", "4" or "realtime" => "RealTime", _ => "Normal"
            },
            PreferredIpStack = Val("LaunchPreferredIpStack").ToLowerInvariant() switch
            {
                "0" or "preferv4" => "IPv4", "2" or "preferv6" => "IPv6", _ => "JavaDefault"
            },
            Renderer = Number("LaunchAdvanceRenderer") switch { 1 => "llvmpipe", 2 => "d3d12", 3 => "zink", _ => null },
            LockMemory = Flag("LaunchAdvanceLockMemory"),
            UseJavaExe = Flag("LaunchAdvanceNoJavaw"),
            DisableJavaWrapper = Flag("LaunchAdvanceDisableJLW", true),
            DisableLegacyFix = Flag("LaunchAdvanceDisableLF"),
            DisableLwjglUnsafeAgent = Flag("LaunchAdvanceDisableLwjglUnsafeAgent"),
            DisableCrashAnalysis = Flag("LaunchAdvanceDisableCrashAnalysis"),
            SetGpuPreference = Flag("LaunchAdvanceGraphicCard", true)
        };
        var download = defaults.Download with
        {
            MaxConcurrentThreads = Math.Clamp(Number("ToolDownloadThread", 63), 0, 255) + 1,
            FileConnectionLimit = Math.Clamp(Number("ToolDownloadFileConnection", 7), 0, 7) + 1,
            BandwidthLimitKbps = DownloadSettings.SpeedAtStep(Math.Clamp(Number("ToolDownloadSpeed", 42), 0, 42)),
            FileSource = Number("ToolDownloadSource", 1), VersionListSource = Number("ToolDownloadVersion", 1),
            CommunitySource = Number("ToolDownloadMod"), HttpMode = Number("ToolDownloadHttpMode"),
            FileNameFormat = Number("ToolDownloadTranslateV2", 1), ModNameStyle = Number("ToolDownloadTranslate"),
            QuickDownloadBehavior = Number("ToolDownloadQuickBehavior"),
            AutoSelectInstance = Flag("ToolDownloadAutoSelectVersion", true),
            AutoChangeLanguage = Flag("ToolHelpChinese", true),
            AutoInstallDependencies = Flag("ToolDownloadAutoInstallDependencies", true),
            HideQuilt = Flag("ToolDownloadIgnoreQuilt", true), ReadClipboard = Flag("ToolDownloadClipboard"),
            ReleaseNotice = Flag("ToolUpdateRelease"), SnapshotNotice = Flag("ToolUpdateSnapshot"),
            FixAuthlib = Flag("ToolFixAuthlib", true), SkipFileReuse = Flag("SystemDebugSkipCopy")
        };
        var appearance = defaults.Appearance with
        {
            FontFamily = Val("UiFont"), MotdFontFamily = Val("UiMotdFont"),
            ShowStartupLogo = Flag("UiLauncherLogo", true), ShowLaunchingHint = Flag("UiShowLaunchingHint", true),
            LockWindowSize = Flag("UiLockWindowSize"), LauncherTitleMode = Number("UiLogoType", 1),
            LauncherTitleText = Val("UiLogoText"), WindowOpacity = Number("UiLauncherTransparent", 600),
            BackgroundMode = Number("UiBackgroundSuit"), BackgroundBlur = Number("UiBackgroundBlur"),
            CustomBackgroundOpacity = Number("UiBackgroundOpacity", 220) / 1000d,
            PauseVideoInGame = Flag("UiAutoPauseVideo", true), AnimationTick = Number("SystemDebugAnim", 9),
            Theme = Val("UiDarkMode").ToLowerInvariant() switch
            {
                "1" or "dark" => ThemePreference.Dark, "2" or "system" => ThemePreference.System, _ => ThemePreference.Light
            },
        };
        return defaults with
        {
            Launch = launch, Download = download, Appearance = appearance,
            Language = Val("UiLanguage", "auto"), FormatCulture = Val("UiFormatCulture", "auto"),
            MaxGameLog = Number("SystemMaxLog", 13),
            Network = defaults.Network with
            {
                ProxyMode = Number("SystemHttpProxyType", 1) == 0 ? ProxyMode.Direct : ProxyMode.System,
                EnableDoH = Flag("SystemNetEnableDoH", true),
                DisableHardwareAcceleration = Flag("SystemDisableHardwareAcceleration"),
                EnableDebugLogging = Flag("SystemDebugMode"), AddRandomDelay = Flag("SystemDebugDelay")
            },
        };
    }
}
