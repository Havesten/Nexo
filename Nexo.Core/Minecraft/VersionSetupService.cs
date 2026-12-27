using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Storage;

namespace Nexo.Core.Minecraft;

public sealed partial class VersionSetupService : IVersionSetupService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    // Read the flat instance options only. Commands, class paths, Java executables and
    // extra arguments from an imported game directory must never run without review.
    internal static VersionSetup ReadExistingSetup(string directory) => ReadExistingSetup(directory, out _);

    internal static VersionSetup ReadExistingSetup(string directory,
        out (bool Favorite, InstanceCategory Category, string? Note, string? Icon, long LaunchCount,
            string? PackVersion, ModpackProject? Modpack) display)
    {
        var config = Path.Combine(directory, "PCL");
        var values = ReadFlatOptions(config);
        string? Value(string key) => values.GetValueOrDefault(key) is { Length: > 0 } s ? s : null;
        bool? Flag(string key) => Value(key)?.ToLowerInvariant() switch
        {
            "1" or "true" => true, "0" or "false" => false, _ => null
        };
        int Number(string key, int fallback = 0) => int.TryParse(Value(key), out var n) ? n : fallback;
        var type = (InstanceCategory)Number("DisplayType");
        var icon = File.Exists(Path.Combine(config, "Logo.png")) ? "legacy" :
            Flag("LogoCustom") == true && Value("Logo") is { Length: > 0 } logo ? Path.GetFileNameWithoutExtension(logo) :
            File.Exists(Path.Combine(directory, "icon.png")) ? "pack" : null;
        display = (Flag("IsStar") == true, type is >= InstanceCategory.Automatic and <= InstanceCategory.AprilFools ? type : InstanceCategory.Automatic,
            Value("CustomInfo"), icon, Math.Max(0, Number("VersionLaunchCount")),
            ModpackProject.Label(Value("VersionModpackVersion")),
            ModpackProject.From(Value("VersionModpackSource"), Value("VersionModpackId")));
        var isolation = Flag("VersionArgumentIndieV2") ?? (Number("VersionArgumentIndie") switch
        {
            1 => true, 2 => false, _ => (bool?)null
        });
        if (isolation is null)
        {
            var mods = Path.Combine(directory, "mods");
            var saves = Path.Combine(directory, "saves");
            if ((Directory.Exists(mods) && Directory.EnumerateFiles(mods).Any())
                || (Directory.Exists(saves) && Directory.EnumerateDirectories(saves).Any())) isolation = true;
        }
        var initial = Number("VersionRamCustomInitial");
        var max = TickToMemoryMb(Number("VersionRamCustom", 15));
        return new VersionSetup(
            Isolation: isolation switch { true => IsolationMode.Enabled, false => IsolationMode.Disabled, _ => IsolationMode.FollowGlobal },
            WindowTitle: Value("VersionArgumentTitle"),
            KeepOriginalWindowTitle: Flag("VersionArgumentTitleEmpty") == true,
            CustomVersionInfo: Value("VersionArgumentInfo"),
            MemoryMode: Number("VersionRamType", 2) switch
            {
                0 => MemoryAllocationMode.Auto, 1 => MemoryAllocationMode.Custom, _ => MemoryAllocationMode.FollowGlobal
            },
            MaxMemoryMb: max,
            InitialMemoryMb: initial > 0 ? Math.Min(max, TickToMemoryMb(initial)) : null,
            AutoJoinServer: Value("VersionServerEnter"),
            WaitPreLaunchCommand: Flag("VersionAdvanceRunWait") ?? true,
            DisableModUpdateCheck: Flag("VersionAdvanceDisableModUpdate") == true,
            UseDebugLog4j: Flag("VersionUseDebugLog4j2Config") == true,
            Renderer: Number("VersionAdvanceRenderer") switch
            {
                1 => "native", 2 => "llvmpipe", 3 => "d3d12", 4 => "zink", _ => null
            },
            DisableJavaWrapper: Flag("VersionAdvanceDisableJLW") == true,
            DisableLegacyFix: Flag("VersionAdvanceDisableLF") == true,
            DisableLwjglUnsafeAgent: Flag("VersionAdvanceDisableLwjglUnsafeAgent") == true);
    }

    internal static Dictionary<string, string> ReadFlatOptions(string config)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var yaml = Path.Combine(config, "config.v1.yml");
        var ini = Path.Combine(config, "Setup.ini");
        var file = File.Exists(yaml) ? yaml : ini;
        if (File.Exists(file) && new FileInfo(file) is { Length: <= 1024 * 1024, LinkTarget: null }
            && new DirectoryInfo(config).LinkTarget is null)
        {
            foreach (var line in File.ReadLines(file))
            {
                if (line.Length == 0 || line[0] == '#' || char.IsWhiteSpace(line[0])) continue;
                var split = file == ini ? line.AsSpan().IndexOfAny(':', '=') : line.IndexOf(':');
                if (split < 1) continue;
                var key = line[..split].Trim().Trim('"', '\'');
                var value = line[(split + 1)..].Trim();
                if (file == yaml && value.Length > 1)
                {
                    if (value[0] == '\'' && value[^1] == '\'') value = value[1..^1].Replace("''", "'");
                    else if (value[0] == '"' && value[^1] == '"')
                    {
                        try { value = JsonSerializer.Deserialize<string>(value) ?? ""; }
                        catch (JsonException) { continue; }
                    }
                    else if (value.IndexOf(" #", StringComparison.Ordinal) is >= 0 and var comment)
                        value = value[..comment].TrimEnd();
                }
                values[key] = value;
            }
        }
        return values;
    }

    internal static int MemoryTick(double gb) => Math.Clamp((int)Math.Floor((gb switch
    {
        <= 1.5 => (gb - 0.3) * 10,
        <= 8 => (gb - 1.5) * 2 + 12,
        <= 16 => gb - 8 + 25,
        _ => (gb - 16) / 2 + 33
    }) + 1e-6), 0, 153);

    internal static int TickToMemoryMb(int value)
    {
        var tick = Math.Clamp(value, 0, 153);
        var gb = tick switch
        {
            <= 12 => tick * 0.1 + 0.3,
            <= 25 => (tick - 12) * 0.5 + 1.5,
            <= 33 => tick - 25 + 8,
            _ => (tick - 33) * 2 + 16
        };
        return (int)Math.Floor(gb * 1024);
    }

    internal const int MinimumMemoryMb = 307;

    internal static int MemoryLimitMb(GameInstance? instance, VersionSetup setup, GlobalLaunchSettings launch,
        long availableBytes, int modCount, bool is32Bit)
    {
        var followGlobal = setup.MemoryMode == MemoryAllocationMode.FollowGlobal;
        var mode = followGlobal ? launch.DefaultMemoryMode : setup.MemoryMode;
        if (mode == MemoryAllocationMode.Custom)
            return Math.Clamp(followGlobal ? launch.DefaultMaxMemoryMb : setup.MaxMemoryMb,
                MinimumMemoryMb, is32Bit ? 1024 : 256 * 1024);

        var hasOptiFine = instance is not null && !instance.Loaders.IsDefaultOrEmpty &&
            instance.Loaders.Any(l => l.Type == LoaderType.OptiFine);
        return ComputeRecommendedMemoryMb(availableBytes, modCount, instance?.HasModLoader == true, hasOptiFine, is32Bit);
    }

    internal static int CountMemoryMods(GameInstance instance, string gameDirectory)
    {
        if (!instance.HasModLoader) return 0;
        var folder = Path.Combine(gameDirectory, "mods");
        try { return Directory.Exists(folder) ? Directory.EnumerateFiles(folder).Count() : 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return instance.ModCount; }
    }

    private readonly SemaphoreSlim _writer = new(1, 1);

    private static async Task<VersionSetup> ReadAsync(string path, CancellationToken ct)
    {
        try
        {
            var text = await LauncherStore.ReadAsync(path, ct).ConfigureAwait(false);
            if (text.Length > 4 * 1024 * 1024) throw new JsonException("版本设置过大。");
            return JsonSerializer.Deserialize<VersionSetup>(text, JsonOptions)
                ?? throw new JsonException("版本设置文件为空。");
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }

    public async Task<VersionSetup> GetAsync(Guid instanceId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var path = SetupFilePath(instanceId);
        if (!LauncherStore.Exists(path)) return new();
        try { return await ReadAsync(path, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public Task SaveAsync(Guid instanceId, VersionSetup setup, CancellationToken ct = default) =>
        WriteAsync(instanceId, setup, null, ct);

    public Task<VersionSetup> UpdateAsync(Guid instanceId, Func<VersionSetup, VersionSetup> change, CancellationToken ct = default) =>
        WriteAsync(instanceId, null, change, ct);

    private async Task<VersionSetup> WriteAsync(Guid instanceId, VersionSetup? replacement,
        Func<VersionSetup, VersionSetup>? change, CancellationToken ct)
    {
        var path = SetupFilePath(instanceId);
        await _writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            NexoPaths.EnsureAll();
            // A failed read must never turn an ordinary field edit into a full reset.
            var setup = replacement ?? change!(await ReadAsync(path, ct).ConfigureAwait(false));
            var json = JsonSerializer.Serialize(setup, JsonOptions);
            if (System.Text.Encoding.UTF8.GetByteCount(json) > 4 * 1024 * 1024) throw new IOException("版本设置过大。");
            await LauncherStore.WriteAsync(path, json, ct).ConfigureAwait(false);
            return setup;
        }
        finally { _writer.Release(); }
    }

    public async Task ResetAsync(Guid instanceId, CancellationToken ct = default)
    {
        await _writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var path = SetupFilePath(instanceId);
            LauncherStore.Delete(path);
        }
        finally { _writer.Release(); }
    }

    public Task<MemorySnapshot> GetMemorySnapshotAsync(CancellationToken ct = default)
    {
        if (OperatingSystem.IsWindows())
        {
            var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref status) && status.ullTotalPhys > 0)
            {
                var total = (long)status.ullTotalPhys;
                var avail = (long)status.ullAvailPhys;
                var used = Math.Max(0, total - avail);
                var recMb = ComputeRecommendedMemoryMb(avail, modCount: 0, isModable: false, hasOptiFine: false, is32BitJava: false);
                return Task.FromResult(new MemorySnapshot(total, used, recMb * 1024L * 1024L));
            }
        }
        var fallbackTotal = 16L * 1024 * 1024 * 1024;
        return Task.FromResult(new MemorySnapshot(fallbackTotal, 6L * 1024 * 1024 * 1024, 4L * 1024 * 1024 * 1024));
    }

    /// <summary>
    /// PCL 1:1 4-stage diminishing-ratio auto-memory curve (1.0 / 0.7 / 0.4 / 0.15)
    /// scaling smoothly with available RAM, mod count, and 32-bit Java 1 GiB cap.
    /// </summary>
    public static int ComputeRecommendedMemoryMb(
        long availableBytes,
        int modCount = 0,
        bool isModable = false,
        bool hasOptiFine = false,
        bool is32BitJava = false)
    {
        var ramAvail = Math.Round(Math.Max(0, availableBytes) / (1024d * 1024d * 1024d), 1);
        double minGb, t1, t2, t3;
        if (isModable)
        {
            var m = Math.Max(0, modCount);
            minGb = 0.5 + m / 150d;
            t1 = 1.5 + m / 90d;
            t2 = 2.7 + m / 50d;
            t3 = 4.5 + m / 25d;
        }
        else if (hasOptiFine)
        {
            minGb = 0.5; t1 = 1.5; t2 = 3.0; t3 = 5.0;
        }
        else
        {
            minGb = 0.5; t1 = 1.5; t2 = 2.5; t3 = 4.0;
        }

        double ramGive = 0;
        double remaining = ramAvail;
        var stages = new (double Target, double Ratio)[]
        {
            (t1, 1.0),
            (t2, 0.7),
            (t3, 0.4),
            (t3 * 2.0, 0.15)
        };

        var prevTarget = 0d;
        foreach (var (target, ratio) in stages)
        {
            if (remaining < 0.1) break;
            var delta = Math.Max(0, target - prevTarget);
            var add = Math.Min(remaining * ratio, delta);
            ramGive += add;
            remaining -= add / ratio;
            prevTarget = target;
        }

        ramGive = Math.Round(Math.Max(ramGive, minGb), 1);
        if (is32BitJava)
            ramGive = Math.Min(1.0, ramGive);

        return Math.Max(512, (int)Math.Floor(ramGive * 1024));
    }

    private static string SetupFilePath(Guid instanceId) =>
        Path.Combine(NexoPaths.SetupsDirectory, $"{instanceId:N}.json");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}
