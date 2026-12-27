using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Java;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Java;

/// <summary>Combines the base game's age, loader limits and the effective launch profile.</summary>
internal sealed record JavaLaunchRequirements(int Min, int? Max, ImmutableArray<int> Allowed, bool OldForge)
{
    internal static async Task<JavaLaunchRequirements> ReadAsync(string root, string profile,
        string gameVersion, ImmutableArray<LoaderInfo> loaders, CancellationToken ct)
    {
        int? requested = null;
        string? localJar = null;
        int[]? compatible = null;
        DateOnly? release = null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Read the child first. Unspecified keys are inherited independently, including across renamed profiles.
        while (!string.IsNullOrWhiteSpace(profile))
        {
            ct.ThrowIfCancellationRequested();
            VersionProfile.RequireName(profile);
            if (!seen.Add(profile) || seen.Count > VersionProfile.MaxInheritance) throw new InvalidDataException("游戏版本配置循环继承或层级过多。");
            var file = Path.Combine(root, "versions", profile, profile + ".json");
            if (!File.Exists(file)) break; // An uninstalled parent can still be obtained during file repair.
            using var doc = await VersionProfile.ReadLocalAsync(file, profile, ct).ConfigureAwait(false);
            var data = doc.RootElement;
            if (data.ValueKind != JsonValueKind.Object) throw new InvalidDataException("游戏版本配置不正确。");
            if (localJar is null && requested is null)
            {
                var jar = data.TryGetProperty("jar", out var jarId) && jarId.ValueKind == JsonValueKind.String &&
                    jarId.GetString() is { Length: > 0 } candidate ? VersionProfile.RequireName(candidate) : profile;
                var jarJson = Path.Combine(root, "versions", jar, jar + ".json");
                if (File.Exists(Path.ChangeExtension(jarJson, ".jar")) && new FileInfo(jarJson).Directory?.LinkTarget is null)
                    localJar = jarJson;
            }
            if (data.TryGetProperty("javaVersion", out var java) && java.ValueKind == JsonValueKind.Object &&
                java.TryGetProperty("majorVersion", out var major)) requested ??= Major(major);
            if (data.TryGetProperty("java_version", out var legacy)) requested ??= Major(legacy);
            if (compatible is null && data.TryGetProperty("compatibleJavaMajors", out var list) && list.ValueKind == JsonValueKind.Array)
                compatible = list.EnumerateArray().Select(Major).OfType<int>().Distinct().Order().ToArray();
            if (data.TryGetProperty("releaseTime", out var time) && time.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(time.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
                release = DateOnly.FromDateTime(date.DateTime);
            if (!data.TryGetProperty("inheritsFrom", out var parent) || parent.ValueKind != JsonValueKind.String) break;
            profile = parent.GetString() ?? "";
        }

        if (requested is null && localJar is not null)
        {
            ct.ThrowIfCancellationRequested();
            requested = VersionProfile.ReadClientMetadata(localJar).JavaMajor;
        }
        var (min, max) = JavaManagerService.ResolveJavaVersionRange(gameVersion, loaders);
        if (!MinecraftVersionHelper.TryParseReleaseNumbers(gameVersion, out _, out _, out _))
        {
            var baseMin = release switch
            {
                { } d when d >= new DateOnly(2024, 4, 2) => 21,
                { } d when d >= new DateOnly(2021, 11, 16) => 17,
                { } d when d >= new DateOnly(2021, 5, 11) => 16,
                { Year: >= 2001 } => 8,
                _ => requested ?? min
            };
            if (release is { Year: >= 2001 } old && old <= new DateOnly(2013, 5, 1)) max = 8;
            if (loaders.IsDefaultOrEmpty || !loaders.Any(l => l.Type is LoaderType.LabyMod or LoaderType.Cleanroom))
                min = baseMin;
        }
        if (requested is { } required) min = Math.Max(min, required);
        if (max < min) max = null;
        ImmutableArray<int> allowed = [];
        if (compatible is { Length: > 0 })
        {
            allowed = [.. compatible.Where(x => x >= min && (max is null || x <= max))];
            if (allowed.IsEmpty) allowed = [.. compatible];
            min = allowed[0];
            max = allowed[^1];
        }
        return new(min, max, allowed, JavaManagerService.NeedsOldForgeJava(loaders));

        static int? Major(JsonElement value) =>
            int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n is > 0 and < 1000 ? n : null;
    }

    internal bool Allows(int major) => major >= Min && (Max is null || major <= Max) &&
        (Allowed.IsDefaultOrEmpty || Allowed.Contains(major));

    internal bool Matches(JavaRuntimeInfo runtime)
    {
        if (!Allows(runtime.MajorVersion)) return false;
        if (!OldForge || runtime.MajorVersion != 8) return true;
        // Some 1.16 Forge releases are incompatible with the changes after 8u321.
        return ParseJava8Update(runtime.Version) is null or <= 321;
    }

    internal static int? ParseJava8Update(string version)
    {
        var start = version.StartsWith("1.8.0_", StringComparison.Ordinal) ? 6 :
            version.StartsWith("8.0.", StringComparison.Ordinal) ? 4 : version.StartsWith("8u", StringComparison.OrdinalIgnoreCase) ? 2 : 0;
        if (start == 0) return null;
        var end = start;
        while (end < version.Length && char.IsAsciiDigit(version[end])) ++end;
        return int.TryParse(version.AsSpan(start, end - start), out var update) ? update : null;
    }

    internal string Describe() =>
        OldForge && Max == 8 ? "Java 8（不高于 8u321）" :
        !Allowed.IsDefaultOrEmpty ? "Java " + string.Join("、", Allowed) :
        Min == Max ? $"Java {Min}" : Max is null ? $"Java {Min} 或更高版本" : $"Java {Min} 至 {Max}";

    internal async Task<JavaRuntimeInfo> SelectAsync(IJavaManagerService java, GameInstance instance,
        VersionSetup setup, bool useAutomaticOnce, CancellationToken ct)
    {
        var path = useAutomaticOnce ? null : setup.JavaExecutablePath;
        JavaRuntimeInfo? pinned = null;
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            pinned = await java.ResolveBestForInstanceAsync(instance.GameVersion, instance.Loaders, path, ct).ConfigureAwait(false);
            if (pinned?.IsEnabled == false) pinned = null;
            if (pinned is not null && (setup.IgnoreJavaCompatibility || Matches(pinned))) return pinned;
        }

        JavaRuntimeInfo? best = null;
        for (var i = 0; i < 2 && best is null; ++i)
        {
            var pool = (await java.ScanAsync(i == 1, ct).ConfigureAwait(false))
                .Where(x => x.IsEnabled && File.Exists(x.ExecutablePath)).ToArray();
            best = JavaManagerService.SelectBestJavaFromPool(pool.Where(Matches), Min, Max);
            if (best is null && setup.IgnoreJavaCompatibility)
                best = pool.FirstOrDefault(x => x.IsPreferred) ?? pool.FirstOrDefault();
        }
        if (best is not null && pinned is null) return best;

        var reason = pinned is null ? $"启动 {instance.Name} 需要 {Describe()}。" :
            $"指定的 Java {pinned.Version} 不兼容，启动 {instance.Name} 需要 {Describe()}。";
        if (best is not null) throw new JavaRuntimeRequiredException(reason, best.MajorVersion, false);
        var available = java.GetInstallOptions().Select(x => x.MajorVersion).Where(Allows).Order().FirstOrDefault();
        if (available > 0) throw new JavaRuntimeRequiredException(reason, available, true);
        throw new InvalidOperationException(reason + "请在「设置 → Java 管理」中导入对应版本。");
    }
}
