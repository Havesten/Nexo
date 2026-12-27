using System.Diagnostics;
using CmlLib.Core;
using CmlLib.Core.Auth;
using CmlLib.Core.ProcessBuilder;
using CmlLib.Core.Version;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Java;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Java;

namespace Nexo.Core.Minecraft;

public sealed partial class InstanceService
{
    private static MinecraftPath CreateLaunchPath(string root, GameInstance inst, bool isolated) =>
        isolated ? new MinecraftPath(inst.Directory)
        {
            Assets = Path.Combine(root, "assets"),
            Library = Path.Combine(root, "libraries"),
            Versions = Path.Combine(root, "versions"),
            Runtime = Path.Combine(root, "runtime")
        } : new MinecraftPath(root);

    internal static (int Width, int Height) ResolveGameWindowSize(GameInstance inst, VersionSetup setup,
        GlobalSettings global, JavaRuntimeInfo java, LauncherWindowMetrics? window)
    {
        var size = ResolveEffectiveWindowMode(setup, global) switch
        {
            WindowResolutionMode.Custom when setup.WindowMode == WindowResolutionMode.Custom =>
                (setup.WindowWidth, setup.WindowHeight),
            WindowResolutionMode.Custom => (global.Launch.DefaultWindowWidth, global.Launch.DefaultWindowHeight),
            WindowResolutionMode.Launcher when window is { Width: > 0, Height: > 0 } => (window.Width, window.Height),
            _ => (854, 480)
        };
        var (w, h) = (Math.Max(100, size.Item1), Math.Max(100, size.Item2));
        if (window is { DpiScale: > 1 and <= 8 } && java.MajorVersion == 8
            && JavaLaunchRequirements.ParseJava8Update(java.Version) is >= 200 and <= 321
            && MinecraftVersionHelper.TryParseReleaseNumbers(inst.GameVersion, out var major, out var minor, out _)
            && major == 1 && minor <= 12
            && (inst.Loaders.IsDefaultOrEmpty || !inst.Loaders.Any(l => l.Type is LoaderType.OptiFine or LoaderType.Forge)))
            return ((int)Math.Round(w / window.DpiScale), (int)Math.Round(h / window.DpiScale));
        return (w, h);
    }

    internal static async Task<Process> BuildLaunchProcessAsync(MinecraftLauncher launcher, IVersion profile,
        GameInstance inst, VersionSetup setup, GlobalSettings global, JavaRuntimeInfo java, MSession session,
        int maxMb, int minMb, List<MArgument> jvm, LaunchRequest? request, CancellationToken ct)
    {
        AppendPclJvmArguments(jvm, setup, global, java, maxMb);
        var gameArgs = BuildExtraGameArguments(setup, global);
        var server = !string.IsNullOrWhiteSpace(request?.ServerAddress) ? request.ServerAddress : setup.AutoJoinServer;
        var release = LaunchCompatibility.ResolveGameRelease(profile);
        ApplyQuickPlayArguments(gameArgs, inst.GameVersion, server, request?.WorldName, out var ip, out var port, release);
        if (ip is not null)
            gameArgs.Add(new MArgument(["--server", ip, "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture)]));
        var (width, height) = ResolveGameWindowSize(inst, setup, global, java, request?.LauncherWindow);
        if (release.Year > 2000 && release < new DateTime(2013, 6, 17)) (width, height) = (0, 0);
        var compatibility = LaunchCompatibility.Resolve(profile, setup, global.Launch, java, library =>
            library.IsClientRequired && library.Artifact is not null &&
            launcher.RulesEvaluator.Match(library.Rules, launcher.RulesContext));
        var patch = await LocalGamePatch.ResolveAsync(setup.CorePatch, inst.GameVersion, ct).ConfigureAwait(false);
        if (patch is not null) setup = setup with { ExtraClasspath = string.IsNullOrWhiteSpace(setup.ExtraClasspath)
            ? patch : setup.ExtraClasspath + ";" + patch };
        var fix = await GameFixes.ArgumentAsync(inst.GameVersion, profile, setup.GameFixes ?? global.Launch.GameFixes,
            java.MajorVersion, session.Username, ct).ConfigureAwait(false);
        if (fix is not null) jvm.Insert(0, new MArgument(fix));
        var effective = await compatibility.ApplyAsync(profile, launcher.MinecraftPath, setup, java, jvm, ct).ConfigureAwait(false);
        var arguments = new LaunchArgumentProfile(launcher, width > 0 && height > 0);
        var versionType = ResolveVersionType(setup, global);
        effective = arguments.Game(effective, inst, gameArgs, versionType.Length == 0);
        var options = new MLaunchOption
        {
            Session = session,
            NativesDirectory = await GameNativeLibraries.PrepareAsync(launcher, effective, inst.Directory, ct).ConfigureAwait(false),
            JavaPath = ResolveJavaExecutable(java.ExecutablePath, global.Launch.UseJavaExe),
            MaximumRamMb = Math.Max(VersionSetupService.MinimumMemoryMb, maxMb),
            MinimumRamMb = Math.Clamp(minMb, 0, Math.Max(VersionSetupService.MinimumMemoryMb, maxMb)),
            ScreenWidth = width,
            ScreenHeight = height,
            FullScreen = ResolveEffectiveWindowMode(setup, global) == WindowResolutionMode.Fullscreen,
            GameLauncherName = "Nexo",
            GameLauncherVersion = LauncherRelease.Version,
            JvmArgumentOverrides = arguments.Jvm(effective, jvm),
            VersionType = LaunchArgumentProfile.PrepareForBuilder(versionType),
            ArgumentDictionary = new Dictionary<string, string>
            {
                ["libraries_directory"] = launcher.MinecraftPath.Library,
                ["access_token"] = session.AccessToken ?? ""
            }
        };
        ct.ThrowIfCancellationRequested();
        var process = launcher.BuildProcess(effective, options);
        if (compatibility.JavaWrapper) JavaLaunchBootstrap.EncodeGameProcess(process.StartInfo);
        return process;
    }
}
