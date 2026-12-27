using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Java;
using Nexo.Core.Minecraft;
using Nexo.Core.Storage;

namespace Nexo.Core.Java;

public sealed partial class JavaManagerService : IJavaManagerService
{
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private List<JavaRuntimeInfo>? _cached;
    private HashSet<string>? _scannedRoots;

    public async Task<ImmutableArray<JavaRuntimeInfo>> ScanAsync(bool forceRescan = false, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var download = _settings is null ? null : (await _settings.GetAsync(ct).ConfigureAwait(false)).Download;
            string[] roots = download is null ? [] : [download.DefaultMinecraftDirectory, .. download.AlternateMinecraftDirectories ?? []];
            if (!forceRescan && _cached is not null && _scannedRoots?.SetEquals(roots) == true)
                return _cached.ToImmutableArray();
            var results = await Task.Run(() => ScanInstalled(roots, ct), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            _scannedRoots = new(roots, StringComparer.OrdinalIgnoreCase);
            _cached = results;
            SaveRegistry(results);
            return results.ToImmutableArray();
        }
        finally
        {
            _lock.Release();
        }
    }

    private static bool IsManagedPath(string path) =>
        path.StartsWith(NexoPaths.ManagedRuntimesDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static List<JavaRuntimeInfo> ScanInstalled(string[] minecraftRoots, CancellationToken ct)
    {
        var saved = LoadRegistry();
        saved.RemoveAll(x => x is null || string.IsNullOrWhiteSpace(x.ExecutablePath) ||
            !Path.IsPathFullyQualified(x.ExecutablePath) || !IsJavaBinary(x.ExecutablePath) || !File.Exists(x.ExecutablePath));
        var existing = saved.GroupBy(x => InstallationKey(x.ExecutablePath), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in saved)
            if (File.Exists(s.ExecutablePath)) candidates.Add(s.ExecutablePath);

        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(javaHome)) AddJavaBinCandidate(candidates, Path.Combine(javaHome, "bin"));

        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var seg in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            AddJavaBinCandidate(candidates, seg.Trim().Trim('"'));

        // PCL Scanner 1:1: Windows Registry (JavaSoft, WOW6432Node, Azul Zulu, BellSoft Liberica)
        if (OperatingSystem.IsWindows())
            ScanWindowsRegistry(candidates);

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var vendorFolderNames = new[]
        {
            "Java", "Eclipse Adoptium", "AdoptOpenJDK", "Zulu", "Microsoft",
            "BellSoft", "Amazon Corretto", "Semeru", "Oracle", "GraalVM", "Dragonwell"
        };

        var roots = new List<string>
        {
            NexoPaths.ManagedRuntimesDirectory,
            Path.Combine(NexoPaths.DefaultMinecraftDirectory, "runtime"),
            Path.Combine(appData, ".minecraft", "runtime"),
            // Official Microsoft Store Minecraft Launcher runtime
            Path.Combine(localApp, "Packages", "Microsoft.4297127D64EC6_8wekyb3d8bbwe", "LocalCache", "Local", "runtime"),
            Path.Combine(userProfile, ".jdks"),
            Path.Combine(localApp, "Programs")
        };
        foreach (var gameRoot in minecraftRoots)
            if (!string.IsNullOrWhiteSpace(gameRoot)) roots.Add(Path.Combine(gameRoot, "runtime"));
        foreach (var v in vendorFolderNames)
        {
            if (!string.IsNullOrWhiteSpace(pf)) roots.Add(Path.Combine(pf, v));
            if (!string.IsNullOrWhiteSpace(pf86)) roots.Add(Path.Combine(pf86, v));
        }

        // Limit discovery to likely runtime paths. Never spawn executables found by a background scan.
        var search = new List<string> { localApp, userProfile, pf, pf86, AppContext.BaseDirectory };
        if (OperatingSystem.IsWindows())
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                    search.Add(drive.Name);
                    search.Add(Path.Combine(drive.Name, "Program Files"));
                    search.Add(Path.Combine(drive.Name, "Program Files (x86)"));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        foreach (var path in search.Distinct(StringComparer.OrdinalIgnoreCase))
            if (!string.IsNullOrWhiteSpace(path))
                roots.AddRange(JavaFolders(path, ct).Where(dir => LooksLikeRuntime(Path.GetFileName(dir), broad: false)));

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(root)) continue;
            ScanRuntimeFolders(candidates, root, visited, ct);
        }

        var results = new List<JavaRuntimeInfo>();
        foreach (var exe in candidates.DistinctBy(InstallationKey, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (IsExcludedJavaPath(exe)) continue;
            var probed = TryProbeFromReleaseFile(exe) ?? TryReadJavaExecutable(exe);
            if (probed is not null)
            {
                var isManaged = IsManagedPath(exe);
                existing.TryGetValue(InstallationKey(exe), out var prior);
                var enabled = prior?.IsEnabled ?? AutoEnable(probed);
                results.Add(probed with
                {
                    IsManaged = isManaged,
                    IsJdk = IsJdk(exe),
                    IsEnabled = enabled,
                    IsPreferred = enabled && prior?.IsPreferred == true
                });
            }
        }

        results = results
            .OrderByDescending(x => x.MajorVersion)
            .ThenByDescending(x => string.Equals(x.Architecture, "x64", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(x => RuntimeVersion(x))
            .ThenByDescending(x => x.IsJdk)
            .ThenBy(x => GetVendorRank(x.Vendor))
            .ThenBy(x => x.ExecutablePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return results;
    }

    private static bool IsJavaBinary(string path) =>
        Path.GetFileName(path).Equals("javaw.exe", StringComparison.OrdinalIgnoreCase) ||
        Path.GetFileName(path).Equals("java.exe", StringComparison.OrdinalIgnoreCase);

    internal static string InstallationKey(string path) =>
        IsJavaBinary(path) ? Path.GetDirectoryName(Path.GetFullPath(path)) ?? path : path;

    private static bool IsJdk(string executable) =>
        File.Exists(Path.Combine(Path.GetDirectoryName(executable) ?? "", "javac.exe"));

    private static bool AutoEnable(JavaRuntimeInfo installation)
    {
        if (installation.Architecture == "arm64")
            return System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64;
        return Environment.Is64BitOperatingSystem == (installation.Architecture == "x64");
    }

    // Manual edits must be durable before they are reported in the UI. An automatic scan is best-effort.
    private void CommitRegistry(List<JavaRuntimeInfo> list, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        SaveRegistry(list, throwOnError: true);
        _cached = list;
    }

    public async Task SetEnabledAsync(string executablePath, bool enabled, CancellationToken ct = default)
    {
        await ScanAsync(false, ct).ConfigureAwait(false);
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var list = _cached!.ToList();
            var index = list.FindIndex(x => PathEquals(x.ExecutablePath, executablePath));
            if (index < 0 || !File.Exists(list[index].ExecutablePath))
                throw new FileNotFoundException("所选 Java 已移除，请重新扫描。", executablePath);
            if (!enabled && list[index].IsPreferred)
                throw new InvalidOperationException("请先取消该 Java 的默认选择，再禁用它。");
            if (list[index].IsEnabled == enabled) return;
            list[index] = list[index] with { IsEnabled = enabled };
            CommitRegistry(list, ct);
        }
        finally { _lock.Release(); }
    }

    public async Task SetPreferredAsync(string executablePath, CancellationToken ct = default)
    {
        await ScanAsync(false, ct).ConfigureAwait(false);
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var list = _cached!.ToList();
            if (!string.IsNullOrEmpty(executablePath) && !list.Any(x => PathEquals(x.ExecutablePath, executablePath)
                && File.Exists(x.ExecutablePath)))
                throw new FileNotFoundException("所选 Java 已移除，请重新扫描。", executablePath);
            if (list.Any(x => !x.IsEnabled && PathEquals(x.ExecutablePath, executablePath)))
                throw new InvalidOperationException("请先启用此 Java，再将它设为默认。");
            for (var i = 0; i < list.Count; i++)
                list[i] = list[i] with { IsPreferred = PathEquals(list[i].ExecutablePath, executablePath) };
            CommitRegistry(list, ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<JavaRuntimeInfo> ImportAsync(string executablePath, CancellationToken ct = default)
    {
        executablePath = Path.GetFullPath(executablePath.Trim().Trim('"'));
        if (!IsJavaBinary(executablePath)) throw new ArgumentException("请选择 java.exe 或 javaw.exe。");
        if (!File.Exists(executablePath)) throw new FileNotFoundException("未找到指定的 Java 可执行文件。", executablePath);
        var info = TryProbeFromReleaseFile(executablePath) ?? TryReadJavaExecutable(executablePath)
            ?? await ProbeJavaAsync(executablePath, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("所选文件不是有效的 Java 运行时。");
        await ScanAsync(false, ct).ConfigureAwait(false);
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var list = _cached!.ToList();
            var prior = list.FirstOrDefault(x => PathEquals(x.ExecutablePath, info.ExecutablePath));
            info = info with
            {
                IsEnabled = prior?.IsEnabled ?? true,
                IsPreferred = prior is { IsPreferred: true, IsEnabled: true },
                IsManaged = IsManagedPath(info.ExecutablePath),
                IsJdk = IsJdk(info.ExecutablePath)
            };
            list.RemoveAll(x => PathEquals(x.ExecutablePath, info.ExecutablePath));
            list.Insert(0, info);
            CommitRegistry(list, ct);
        }
        finally
        {
            _lock.Release();
        }
        return info;
    }

    public async Task RemoveAsync(string executablePath, CancellationToken ct = default)
    {
        await ScanAsync(false, ct).ConfigureAwait(false);
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var list = _cached!.ToList();
            if (list.RemoveAll(x => PathEquals(x.ExecutablePath, executablePath)) == 0) return;
            CommitRegistry(list, ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    public ImmutableArray<JavaInstallOption> GetInstallOptions() =>
    [
        new(25, "Java 25", "适用于 Minecraft 26.1+ / Cleanroom 0.5+", RuntimeIndex),
        new(21, "Java 21", "适用于 Minecraft 1.20.5 ~ 1.21.x / Cleanroom", RuntimeIndex),
        new(17, "Java 17", "适用于 Minecraft 1.18 ~ 1.20.4", RuntimeIndex),
        new(16, "Java 16", "适用于 Minecraft 1.17.x", RuntimeIndex),
        new(8, "Java 8", "适用于 Minecraft 1.16.5 及更早版本", RuntimeIndex)
    ];

    public Task<JavaRuntimeInfo?> ResolveBestForMinecraftAsync(string mcVersion, string? overridePath = null, CancellationToken ct = default)
        => ResolveBestForInstanceAsync(mcVersion, ImmutableArray<LoaderInfo>.Empty, overridePath, ct);

    public async Task<JavaRuntimeInfo?> ResolveBestForInstanceAsync(
        string mcVersion,
        ImmutableArray<LoaderInfo> loaders,
        string? overridePath = null,
        CancellationToken ct = default)
    {
        var all = await ScanAsync(false, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
        {
            if (!IsJavaBinary(overridePath)) return null;
            var known = all.FirstOrDefault(x => PathEquals(x.ExecutablePath, overridePath));
            if (known is not null) return known.IsEnabled ? known : null;
            return TryProbeFromReleaseFile(overridePath) ?? TryReadJavaExecutable(overridePath);
        }
        var (minMajor, maxMajor) = ResolveJavaVersionRange(mcVersion, loaders);
        var requirements = new JavaLaunchRequirements(minMajor, maxMajor, [], NeedsOldForgeJava(loaders));
        return SelectBestJavaFromPool(all.Where(x => requirements.Matches(x) && File.Exists(x.ExecutablePath)), minMajor, maxMajor);
    }

    /// <summary>
    /// PCL Launch/Java.cs 1:1 [minMajor, maxMajor] compatibility matrix across Vanilla,
    /// Forge, Cleanroom, OptiFine, Fabric, NeoForge, and LiteLoader.
    /// </summary>
    public static (int MinMajor, int? MaxMajor) ResolveJavaVersionRange(string mcVersion, ImmutableArray<LoaderInfo> loaders)
    {
        if (!loaders.IsDefaultOrEmpty && loaders.Any(l => l.Type == LoaderType.LabyMod))
            return (Math.Max(21, RequiredJavaMajor(mcVersion)), null);

        var hasCleanroom = !loaders.IsDefaultOrEmpty && loaders.Any(l => l.Type == LoaderType.Cleanroom);
        if (hasCleanroom)
        {
            var crVer = loaders.First(l => l.Type == LoaderType.Cleanroom).Version ?? "";
            // Cleanroom >= 0.5.0 requires Java 25; < 0.5.0 requires Java 21
            var crParts = crVer.Split('.');
            if (crParts.Length >= 2 && int.TryParse(crParts[0], out var cmaj) && int.TryParse(crParts[1], out var cmin)
                && (cmaj > 0 || cmin >= 5))
                return (25, null);
            return (21, null);
        }

        var min = RequiredJavaMajor(mcVersion);
        int? max = null;

        var hasForge = !loaders.IsDefaultOrEmpty && loaders.Any(l => l.Type == LoaderType.Forge);
        var hasOptiFine = !loaders.IsDefaultOrEmpty && loaders.Any(l => l.Type == LoaderType.OptiFine);
        var hasLiteLoader = !loaders.IsDefaultOrEmpty && loaders.Any(l => l.Type == LoaderType.LiteLoader);

        if (MinecraftVersionHelper.TryParseReleaseNumbers(mcVersion, out var major, out var minor, out var patch))
        {
            if (major == 1 && (minor < 5 || (minor == 5 && patch <= 2)))
                max = 8;

            if (hasForge && major == 1)
            {
                if ((minor == 6 && patch >= 1) || (minor == 7 && patch <= 2))
                    return (7, 7);
                if (minor <= 12)
                    max = Math.Min(max ?? 8, 8);
                else if (minor is 13 or 14)
                    max = Math.Min(max ?? 10, 10);
                else if (minor == 15)
                    max = Math.Min(max ?? 15, 15);
                else if (minor == 16 && NeedsOldForgeJava(loaders))
                    max = 8;
                else if (minor == 18 && hasOptiFine)
                    max = 18;
            }

            if (hasOptiFine && major == 1 && minor <= 12)
                max = Math.Min(max ?? 8, 8);
        }

        if (hasLiteLoader)
            max = Math.Min(max ?? 8, 8);

        if (max.HasValue && max.Value < min)
            min = max.Value;

        return (min, max);
    }

    internal static bool NeedsOldForgeJava(ImmutableArray<LoaderInfo> loaders)
    {
        if (loaders.IsDefaultOrEmpty) return false;
        var forge = loaders.FirstOrDefault(x => x.Type == LoaderType.Forge);
        return Version.TryParse(forge?.Version.Split('-').LastOrDefault(), out var version) &&
            version >= new Version(34, 0, 0) && version <= new Version(36, 2, 25);
    }

    internal static JavaRuntimeInfo? SelectBestJavaFromPool(IEnumerable<JavaRuntimeInfo> pool, int minMajor, int? maxMajor)
    {
        return pool.Where(j => j.IsEnabled && j.MajorVersion >= minMajor && (!maxMajor.HasValue || j.MajorVersion <= maxMajor.Value))
            .OrderByDescending(j => j.IsPreferred)
            .ThenBy(j => j.MajorVersion)
            .ThenByDescending(j => j.Architecture is "x64" or "arm64")
            .ThenByDescending(j => j.IsJdk)
            .ThenBy(j => GetVendorRank(j.Vendor))
            .ThenByDescending(RuntimeVersion)
            .ThenBy(j => j.ExecutablePath, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    private static Version RuntimeVersion(JavaRuntimeInfo runtime)
    {
        if (runtime.MajorVersion == 8 && JavaLaunchRequirements.ParseJava8Update(runtime.Version) is { } update)
            return new Version(8, 0, update);
        var text = runtime.Version.AsSpan();
        var end = 0;
        while (end < text.Length && (char.IsAsciiDigit(text[end]) || text[end] == '.')) end++;
        return Version.TryParse(text[..end], out var version) ? version : new Version(Math.Max(0, runtime.MajorVersion), 0);
    }

    public static int RequiredJavaMajor(string mcVersion)
    {
        if (string.IsNullOrWhiteSpace(mcVersion)) return 21;
        if (mcVersion.StartsWith("1.18-pre1", StringComparison.OrdinalIgnoreCase)) return 16;
        if (mcVersion.Length >= 5 && mcVersion[2] is 'w' or 'W' &&
            int.TryParse(mcVersion.AsSpan(0, 2), out var year) && int.TryParse(mcVersion.AsSpan(3, 2), out var week))
        {
            if (mcVersion.Equals("24w14potato", StringComparison.OrdinalIgnoreCase)) return 17;
            return (year * 100 + week) switch { >= 2414 => 21, >= 2146 => 17, >= 2119 => 16, _ => 8 };
        }
        if (mcVersion.StartsWith("rd-", StringComparison.OrdinalIgnoreCase) || mcVersion.StartsWith("inf-", StringComparison.OrdinalIgnoreCase)
            || mcVersion.StartsWith("c0.", StringComparison.OrdinalIgnoreCase) || mcVersion.Equals("1.RV-Pre1", StringComparison.OrdinalIgnoreCase)
            || mcVersion.StartsWith("3D Shareware", StringComparison.OrdinalIgnoreCase)) return 8;
        if (MinecraftVersionHelper.TryParseReleaseNumbers(mcVersion, out var major, out var minor, out var patch))
        {
            if (major >= 26) return 25;
            if (major > 1) return 21;
            if (minor > 20 || (minor == 20 && patch >= 5)) return 21;
            if (minor >= 18) return 17;
            if (minor == 17) return 16;
            return 8;
        }
        var m = McSemVerRegex().Match(mcVersion ?? "");
        if (!m.Success) return 21;
        if (!int.TryParse(m.Groups[1].Value, out var legacyMinor)) return 21;
        int.TryParse(m.Groups[2].Value, out var legacyPatch);
        if (legacyMinor > 20 || (legacyMinor == 20 && legacyPatch >= 5)) return 21;
        if (legacyMinor >= 18) return 17;
        if (legacyMinor == 17) return 16;
        return 8;
    }

    private static int GetVendorRank(string? vendor) => (vendor ?? "").ToLowerInvariant() switch
    {
        var v when v.Contains("temurin") || v.Contains("adoptium") => 0,
        var v when v.Contains("liberica") || v.Contains("bellsoft") => 1,
        var v when v.Contains("zulu") || v.Contains("azul") => 2,
        var v when v.Contains("corretto") || v.Contains("amazon") => 3,
        var v when v.Contains("microsoft") => 4,
        var v when v.Contains("semeru") || v.Contains("ibm") => 5,
        var v when v.Contains("oracle") => 6,
        var v when v.Contains("dragonwell") || v.Contains("alibaba") => 7,
        var v when v.Contains("tencent") || v.Contains("kona") => 8,
        var v when v.Contains("openjdk") => 9,
        var v when v.Contains("graalvm") => 10,
        var v when v.Contains("jetbrains") => 11,
        _ => 12
    };

    private static bool IsExcludedJavaPath(string path) =>
        path.Contains(@"\javapath\", StringComparison.OrdinalIgnoreCase)
        || path.Contains(@"\java8path\", StringComparison.OrdinalIgnoreCase)
        || path.Contains(@"\Common Files\Oracle\Java\", StringComparison.OrdinalIgnoreCase)
        || path.Contains("netease", StringComparison.OrdinalIgnoreCase);

    private static void ScanWindowsRegistry(HashSet<string> candidates)
    {
        var regRoots = new[]
        {
            @"SOFTWARE\JavaSoft\Java Development Kit",
            @"SOFTWARE\JavaSoft\JDK",
            @"SOFTWARE\JavaSoft\Java Runtime Environment",
            @"SOFTWARE\JavaSoft\JRE",
            @"SOFTWARE\WOW6432Node\JavaSoft\Java Development Kit",
            @"SOFTWARE\WOW6432Node\JavaSoft\JDK",
            @"SOFTWARE\WOW6432Node\JavaSoft\Java Runtime Environment",
            @"SOFTWARE\WOW6432Node\JavaSoft\JRE",
            @"SOFTWARE\Azul Systems\Zulu",
            @"SOFTWARE\BellSoft\Liberica"
        };
        foreach (var subPath in regRoots)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(subPath);
                if (key is null) continue;
                foreach (var name in key.GetSubKeyNames())
                {
                    try
                    {
                        using var sub = key.OpenSubKey(name);
                        var home = (sub?.GetValue("JavaHome") ?? sub?.GetValue("InstallationPath")) as string;
                        if (!string.IsNullOrWhiteSpace(home))
                            AddJavaBinCandidate(candidates, Path.Combine(home!, "bin"));
                    }
                    catch { }
                }
            }
            catch { }
        }
    }

    private static readonly string[] RuntimeKeywords =
    [
        "java", "jdk", "jre", "temurin", "adoptium", "azul", "zulu", "oracle", "amazon", "corretto",
        "dragonwell", "hotspot", "semeru", "kona", "bellsoft", "liberica", "graalvm", "jbr", "openjdk"
    ];

    private static bool LooksLikeRuntime(string name, bool broad)
    {
        if (name.Length == 0 || name[0] == '.' || IsExcludedJavaPath("\\" + name + "\\")) return false;
        if (RuntimeKeywords.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase))) return true;
        if (!broad) return false;
        return name.Contains("runtime", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("environment", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("windows-", StringComparison.OrdinalIgnoreCase) ||
               name.ToLowerInvariant() is "x64" or "x86" or "amd64" or "arm64" or "x86_64" or "aarch64" ||
               char.IsAsciiDigit(name[0]) && name.All(c => char.IsAsciiDigit(c) || c is '.' or '-' or '_' or '+');
    }

    private static List<string> JavaFolders(string path, CancellationToken ct)
    {
        var result = new List<string>();
        try
        {
            var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var child in Directory.EnumerateDirectories(path, "*", options))
            {
                ct.ThrowIfCancellationRequested();
                result.Add(child);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        return result;
    }

    internal static void ScanRuntimeFolders(HashSet<string> candidates, string root, HashSet<string> visited, CancellationToken ct)
    {
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((root, 0));
        while (queue.TryDequeue(out var current))
        {
            ct.ThrowIfCancellationRequested();
            var (dir, depth) = current;
            if (!visited.Add(dir)) continue;
            try
            {
                if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) continue;
                AddJavaBinCandidate(candidates, Path.Combine(dir, "bin"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            if (depth >= 6) continue;
            foreach (var child in JavaFolders(dir, ct))
                if (LooksLikeRuntime(Path.GetFileName(child), broad: true)) queue.Enqueue((child, depth + 1));
        }
    }

    // Legacy Windows installations sometimes omit the release file. The executable's
    // version resources and PE machine field are sufficient for discovery.
    internal static JavaRuntimeInfo? TryReadJavaExecutable(string path)
    {
        if (!OperatingSystem.IsWindows() || !IsJavaBinary(path)) return null;
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            var name = (info.ProductName + " " + info.FileDescription).ToLowerInvariant();
            if (!name.Contains("java") && !name.Contains("jdk") && !name.Contains("jre")) return null;
            var version = info.FileVersion?.Trim();
            if (string.IsNullOrWhiteSpace(version)) return null;
            var major = info.FileMajorPart == 1 ? info.FileMinorPart : info.FileMajorPart;
            if (major is < 1 or > 999) return null;
            using var file = File.OpenRead(path);
            using var reader = new PEReader(file);
            var arch = reader.PEHeaders.CoffHeader.Machine switch
            {
                Machine.Amd64 => "x64",
                Machine.Arm64 => "arm64",
                Machine.I386 => "x86",
                _ => null
            };
            if (arch is null) return null;
            var vendor = info.CompanyName ?? "";
            if (vendor.Contains("Oracle", StringComparison.OrdinalIgnoreCase) && !name.Contains("java(tm)")) vendor = "OpenJDK";
            return new JavaRuntimeInfo(path, version, major, JavaVendor(vendor), arch, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            BadImageFormatException or System.ComponentModel.Win32Exception or NotSupportedException) { return null; }
    }

    private static string JavaVendor(string? company)
    {
        if (string.IsNullOrWhiteSpace(company)) return "OpenJDK";
        return company.ToLowerInvariant() switch
        {
            var s when s.Contains("adoptium") || s.Contains("temurin") || s.Contains("eclipse") => "Eclipse Temurin",
            var s when s.Contains("azul") || s.Contains("zulu") => "Azul Zulu",
            var s when s.Contains("bellsoft") || s.Contains("liberica") => "BellSoft Liberica",
            var s when s.Contains("amazon") || s.Contains("corretto") => "Amazon Corretto",
            var s when s.Contains("microsoft") => "Microsoft OpenJDK",
            var s when s.Contains("oracle") => "Oracle",
            _ => company
        };
    }

    private static void AddJavaBinCandidate(HashSet<string> set, string binDir)
    {
        if (!Directory.Exists(binDir)) return;
        var javaw = Path.Combine(binDir, "javaw.exe");
        if (File.Exists(javaw)) { set.Add(javaw); return; }
        var java = Path.Combine(binDir, "java.exe");
        if (File.Exists(java)) set.Add(java);
    }

    /// <summary>
    /// Fast non-spawning metadata parser reading <javaHome>/release (matching PCL Java Parser).
    /// Avoids spawning java.exe -version for every JDK on disk.
    /// </summary>
    internal static JavaRuntimeInfo? TryProbeFromReleaseFile(string exePath)
    {
        try
        {
            var binDir = Path.GetDirectoryName(exePath);
            var javaHome = string.IsNullOrWhiteSpace(binDir) ? null : Path.GetDirectoryName(binDir);
            if (string.IsNullOrWhiteSpace(javaHome)) return null;
            var releasePath = Path.Combine(javaHome, "release");
            if (new FileInfo(releasePath) is not { Exists: true, Length: > 0 and <= 1024 * 1024, LinkTarget: null }) return null;

            string? ver = null;
            string? impl = null;
            string? arch = null;
            foreach (var rawLine in File.ReadLines(releasePath))
            {
                var eq = rawLine.IndexOf('=');
                if (eq <= 0) continue;
                var k = rawLine[..eq].Trim();
                var v = rawLine[(eq + 1)..].Trim().Trim('"');
                if (k.Equals("JAVA_VERSION", StringComparison.OrdinalIgnoreCase)) ver = v;
                else if (k.Equals("IMPLEMENTOR", StringComparison.OrdinalIgnoreCase)) impl = v;
                else if (k.Equals("OS_ARCH", StringComparison.OrdinalIgnoreCase)) arch = v;
            }
            if (string.IsNullOrWhiteSpace(ver)) return null;
            var major = ver!.StartsWith("1.", StringComparison.Ordinal)
                ? int.Parse(ver.Split('.')[1])
                : int.Parse(new string(ver.Split('.')[0].TakeWhile(char.IsDigit).ToArray()));

            if (major is < 1 or > 999) return null;
            var vendor = JavaVendor(impl);
            var normArch = arch?.ToLowerInvariant() is "aarch64" or "arm64" ? "arm64"
                : (arch ?? "").Contains("64", StringComparison.Ordinal) || (arch ?? "").Contains("amd64", StringComparison.OrdinalIgnoreCase)
                ? "x64"
                : string.IsNullOrWhiteSpace(arch) ? TryReadJavaExecutable(exePath)?.Architecture ?? "x64" : "x86";
            return new JavaRuntimeInfo(exePath, ver, major, vendor, normArch, false);
        }
        catch { return null; }
    }

    private static async Task<JavaRuntimeInfo?> ProbeJavaAsync(string exePath, CancellationToken ct)
    {
        try
        {
            var probeExe = exePath.EndsWith("javaw.exe", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(Path.GetDirectoryName(exePath)!, "java.exe")
                : exePath;
            if (!File.Exists(probeExe)) probeExe = exePath;

            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = probeExe,
                    Arguments = "-version",
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            proc.Start();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using var registration = timeout.Token.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(); } catch { }
            });
            var errors = proc.StandardError.ReadToEndAsync(timeout.Token);
            var output = proc.StandardOutput.ReadToEndAsync(timeout.Token);
            await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var err = await errors.ConfigureAwait(false);
            var std = await output.ConfigureAwait(false);
            if (proc.ExitCode != 0) return null;

            var combined = err + "\n" + std;
            var vm = JavaVerRegex().Match(combined);
            if (!vm.Success) return null;
            var rawVer = vm.Groups[1].Value;
            var major = rawVer.StartsWith("1.", StringComparison.Ordinal)
                ? int.Parse(rawVer.Split('.')[1])
                : int.Parse(rawVer.Split('.')[0]);

            var vendor = combined.Contains("Temurin", StringComparison.OrdinalIgnoreCase) ? "Eclipse Temurin"
                : combined.Contains("Zulu", StringComparison.OrdinalIgnoreCase) ? "Azul Zulu"
                : combined.Contains("Liberica", StringComparison.OrdinalIgnoreCase) ? "BellSoft Liberica"
                : combined.Contains("Corretto", StringComparison.OrdinalIgnoreCase) ? "Amazon Corretto"
                : combined.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) ? "Microsoft OpenJDK"
                : combined.Contains("Oracle", StringComparison.OrdinalIgnoreCase) ? "Oracle"
                : "OpenJDK";
            var arch = combined.Contains("aarch64", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("arm64", StringComparison.OrdinalIgnoreCase) ? "arm64"
                : combined.Contains("64-Bit", StringComparison.OrdinalIgnoreCase) ? "x64" : "x86";
            return new JavaRuntimeInfo(exePath, rawVer, major, vendor, arch, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            return null;
        }
    }

    private static List<JavaRuntimeInfo> LoadRegistry()
    {
        try
        {
            return LauncherStore.Read(NexoPaths.JavaRegistryFile) is { } json
                ? JsonSerializer.Deserialize<List<JavaRuntimeInfo>>(json) ?? [] : [];
        }
        catch (JsonException) { return []; }
    }

    private static void SaveRegistry(List<JavaRuntimeInfo> list, bool throwOnError = false)
    {
        try
        {
            NexoPaths.EnsureAll();
            LauncherStore.Write(NexoPaths.JavaRegistryFile, JsonSerializer.Serialize(list));
        }
        catch (Exception ex) when (!throwOnError && ex is IOException or UnauthorizedAccessException) { }
    }

    [GeneratedRegex(@"1\.(\d+)(?:\.(\d+))?")]
    private static partial Regex McSemVerRegex();

    [GeneratedRegex(@"version\s+""([^""]+)""")]
    private static partial Regex JavaVerRegex();
}
