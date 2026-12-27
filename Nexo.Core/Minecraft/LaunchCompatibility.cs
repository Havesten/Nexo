using System.Runtime.InteropServices;
using System.Text;
using CmlLib.Core;
using CmlLib.Core.Files;
using CmlLib.Core.ProcessBuilder;
using CmlLib.Core.Version;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Java;
using Nexo.Core.Contracts.Settings;

namespace Nexo.Core.Minecraft;

internal readonly record struct LaunchCompatibility(
    bool LegacyFix, bool LegacyMergeSort, bool LwjglAgent, bool JavaWrapper, string? DebugConfig)
{
    internal static void ValidatePath(string path)
    {
        if (path.IndexOfAny(['!', ';']) >= 0)
            throw new InvalidDataException($"游戏路径含有 ! 或 ;，请更改版本名称或游戏目录。{path}");
    }

    internal static bool NeedsPathWarning(GameInstance instance, GlobalLaunchSettings launch) =>
        !launch.SuppressNonAsciiPathWarning && Encoding.Default.CodePage == 65001 &&
        !System.Text.Ascii.IsValid(instance.Directory);

    internal static DateTime ResolveGameRelease(IVersion version)
    {
        var release = default(DateTime);
        var depth = 0;
        for (var profile = version; profile is not null; profile = profile.ParentVersion)
        {
            if (++depth > 32) throw new InvalidDataException("游戏版本配置循环继承或层级过多。");
            // Loader profiles may use their own publication date. Prefer the actual game release.
            if (profile.ReleaseTime.Year > 2000) release = profile.ReleaseTime.Date;
        }
        return release;
    }

    internal static LaunchCompatibility Resolve(IVersion version, VersionSetup setup, GlobalLaunchSettings global,
        JavaRuntimeInfo java, Func<MLibrary, bool> isApplicable)
    {
        var release = ResolveGameRelease(version);
        string? lwjgl = null;
        for (var profile = version; profile is not null && lwjgl is null && !setup.DisableLwjglUnsafeAgent &&
            !global.DisableLwjglUnsafeAgent; profile = profile.ParentVersion)
        {
            const string prefix = "org.lwjgl:lwjgl:";
            foreach (var lib in profile.Libraries)
            {
                if (!lib.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !isApplicable(lib)) continue;
                lwjgl = lib.Name[prefix.Length..].Split(':', '@')[0];
                break;
            }
        }

        var legacy = !global.DisableLegacyFix && !setup.DisableLegacyFix &&
            release.Year > 2000 && release < new DateTime(2013, 6, 25);
        // LegacyFix inspects the original main class and needs the game classpath in premain.
        var wrapper = !legacy && !global.DisableJavaWrapper && !setup.DisableJavaWrapper && OperatingSystem.IsWindows()
            && Encoding.Default.CodePage == 65001 && RuntimeInformation.OSArchitecture != Architecture.Arm64
            && java.Architecture.ToLowerInvariant() is not ("arm64" or "aarch64");
        var debug = !setup.UseDebugLog4j ? null :
            release.Year is > 2000 and < 2017 ? LaunchAssets.LegacyDebugConfig : LaunchAssets.DebugConfig;
        return new(legacy, legacy && release < new DateTime(2011, 5, 25), lwjgl == "3.4.1" && java.MajorVersion >= 9, wrapper, debug);
    }

    /// <summary>Adjust a private process profile only. The installed version and its parents remain reusable.</summary>
    internal async Task<IVersion> ApplyAsync(IVersion version, MinecraftPath path, VersionSetup setup,
        JavaRuntimeInfo java, List<MArgument> jvm, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        MinecraftVersion? copy = null;
        MinecraftVersion Editable() => copy ??= version.ToMutableVersion();
        bool Has(string prefix) => jvm.Any(arg => arg.Values.Any(v => v.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));
        void Prepend(string file)
        {
            var libs = Editable().LibraryList;
            libs.Insert(0, new MLibrary($"nexo.classpath:entry{libs.Count}:1")
            {
                Artifact = new MFileMetadata { Path = file }
            });
        }

        if (LegacyFix)
        {
            var agent = await LaunchAssets.EnsureAsync(LaunchAssets.LegacyFix, ct).ConfigureAwait(false);
            if (!Has("-javaagent:" + agent)) jvm.Add(new MArgument("-javaagent:" + agent));
            if (LegacyMergeSort && !Has("-Djava.util.Arrays.useLegacyMergeSort="))
                jvm.Add(new MArgument("-Djava.util.Arrays.useLegacyMergeSort=true"));
        }
        if (LwjglAgent)
        {
            var agent = await LaunchAssets.EnsureAsync(LaunchAssets.GameFix, ct).ConfigureAwait(false);
            if (agent.Contains('=')) throw new InvalidDataException("启动器数据目录不能包含等号。");
            if (!Has("-javaagent:" + agent + "=lwjgl")) jvm.Insert(0, new MArgument("-javaagent:" + agent + "=lwjgl"));
            jvm.Add(new MArgument("--add-exports=java.base/jdk.internal.misc=org.lwjgl,ALL-UNNAMED"));
        }

        if (!string.IsNullOrWhiteSpace(setup.ExtraClasspath))
        {
            foreach (var part in setup.ExtraClasspath.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var file = part.Trim('"');
                if (file.Length > 0) Prepend(Path.IsPathRooted(file) ? file : Path.Combine(path.BasePath, file));
            }
        }
        if (DebugConfig is not null)
        {
            // The default logging argument is appended after user JVM options, so suppress it on this copy.
            Editable().Logging = new MLogFileMetadata();
            if (!Has("-Dlog4j.configurationFile="))
            {
                var config = await LaunchAssets.EnsureAsync(DebugConfig, ct).ConfigureAwait(false);
                jvm.Add(new MArgument("-Dlog4j.configurationFile=" + config));
            }
        }

        if (JavaWrapper)
        {
            var wrapper = await LaunchAssets.EnsureAsync(LaunchAssets.JavaWrapper, ct).ConfigureAwait(false);
            var main = version.GetInheritedProperty(v => v.MainClass);
            if (string.IsNullOrWhiteSpace(main)) throw new InvalidDataException("游戏缺少启动入口类。");
            if (java.MajorVersion >= 9)
            {
                jvm.Add(new MArgument(JavaLaunchBootstrap.OpenLoader));
                jvm.Add(new MArgument(["--add-exports", "cpw.mods.bootstraplauncher/cpw.mods.bootstraplauncher=ALL-UNNAMED"]));
            }
            // CmlLib appends memory, logging and native JVM arguments after ExtraJvmArguments.
            // Using the main-class slot keeps -jar after all of them, including for inherited versions.
            var child = Editable();
            child.MainClass = "-jar";
            var first = child;
            while (first.ParentVersion is { } parent)
            {
                var clone = parent.ToMutableVersion();
                first.ParentVersion = clone;
                first = clone;
            }
            var args = first == child ? first.GameArguments : first.GameArgumentsForBaseVersion;
            args.Insert(0, new MArgument([wrapper, main]));
        }
        return copy ?? version;
    }
}
