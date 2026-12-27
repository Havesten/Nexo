using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Diagnostics;

namespace Nexo.Core.Minecraft;

public sealed partial class InstanceService
{
    public Task<CrashAnalysis> AnalyzeCrashAsync(Guid sessionId, CancellationToken ct = default)
    {
        if (!_history.TryGetValue(sessionId, out var entry) && _running.TryGetValue(sessionId, out var game))
            entry = (game.Info, game.Log.Tail, game.Directory);
        return Task.Run(() => AnalyzeSessionFilesAsync(entry.Info, entry.GameDir, entry.LogTail, ct), ct);
    }

    internal static async Task<CrashAnalysis> AnalyzeSessionFilesAsync(GameProcessInfo? session, string? directory,
        string? output, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (session is null || string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            return AnalyzeCrashLogs(output ?? "", null, null);

        var cutoff = session.StartedAt.UtcDateTime.AddSeconds(-2);
        // A JVM report is identified by the process. Do not select another game's newer report by timestamp.
        string? crash = await RecentAsync(Path.Combine(directory, "crash-reports"), "crash-*.txt");
        string? java = await RecentAsync(directory, session.ProcessId is > 0 ? $"hs_err_pid{session.ProcessId}.log" : "hs_err_pid*.log");
        var logs = Path.Combine(directory, "logs");
        string? latest = await RecentAsync(logs, "latest.log");
        string? debug = await RecentAsync(logs, "debug.log");
        var mods = new List<string>();
        try
        {
            var folder = new DirectoryInfo(Path.Combine(directory, "mods"));
            if (folder.Exists && folder.LinkTarget is null)
                foreach (var file in folder.EnumerateFiles("*.jar", new EnumerationOptions
                         { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }).Take(4096))
                {
                    ct.ThrowIfCancellationRequested();
                    mods.Add(file.Name);
                }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
        ct.ThrowIfCancellationRequested();
        return AnalyzeCrashLogs(output + "\n" + latest, crash, java, debug, mods);

        async Task<string?> RecentAsync(string root, string pattern)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var folder = new DirectoryInfo(root);
                if (!folder.Exists || folder.LinkTarget != null) return null;
                var file = folder.EnumerateFiles(pattern, new EnumerationOptions
                    { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })
                    .Where(x => x.Length > 0 && x.LastWriteTimeUtc >= cutoff).MaxBy(x => x.LastWriteTimeUtc);
                if (file is null) return null;
                await using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 16384, FileOptions.Asynchronous | FileOptions.SequentialScan);
                return await ReadReportSampleAsync(stream, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
        }
    }

    internal static CrashAnalysis AnalyzeCrashLogs(string combinedLog, string? crashReport, string? hsErr,
        string? debugLog = null, IReadOnlyCollection<string>? installedModFiles = null)
    {
        var signal = FilterCrashInput(combinedLog);
        var report = FilterCrashInput(crashReport);
        var debug = FilterCrashInput(debugLog);
        var jvm = FilterCrashInput(hsErr);
        var text = string.Join('\n', report, signal, debug);
        var causes = new List<string>();
        var suggestions = new List<string>();
        var mods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var modIndex = BuildCrashModIndex(report, debug, installedModFiles);
        bool Has(string needle) => text.Contains(needle, StringComparison.OrdinalIgnoreCase);
        bool Any(params ReadOnlySpan<string> needles)
        {
            foreach (var needle in needles) if (Has(needle)) return true;
            return false;
        }
        void Add(string cause, string advice)
        {
            if (causes.Count >= 12 || causes.Contains(cause)) return;
            causes.Add(cause);
            if (!suggestions.Contains(advice)) suggestions.Add(advice);
        }
        CrashAnalysis Result() => new(causes[0], causes.ToImmutableArray(), suggestions.ToImmutableArray(),
            mods.Take(12).ToImmutableArray());

        if (string.IsNullOrWhiteSpace(text) && string.IsNullOrWhiteSpace(jvm))
        {
            Add("本次退出没有可供分析的日志", "请用「测试启动」重试，查看 Java 是否启动并生成了游戏日志。");
            return Result();
        }
        if (report.Contains("Manually triggered debug crash", StringComparison.OrdinalIgnoreCase))
        {
            Add("使用 F3 + C 手动触发了调试崩溃", "这是游戏的调试功能。重新启动游戏即可。");
            return Result();
        }

        if (jvm.Contains("EXCEPTION_ACCESS_VIOLATION", StringComparison.OrdinalIgnoreCase))
        {
            var frame = Regex.Match(jvm, @"(?im)^[ \t]*#[ \t]*C[ \t]+\[([a-z0-9_]+)\.dll[+\]]").Groups[1].Value.ToLowerInvariant();
            var vendor = frame switch
            {
                _ when frame.StartsWith("nvoglv", StringComparison.Ordinal) => "NVIDIA",
                _ when frame.StartsWith("atio", StringComparison.Ordinal) => "AMD",
                _ when frame.StartsWith("ig", StringComparison.Ordinal) => "Intel",
                _ => null
            };
            if (vendor != null)
                Add($"{vendor} 显卡驱动发生访问冲突（{frame}.dll）", "请更新或回退对应显卡驱动，双显卡电脑还可以在显卡设置中调整 Java 使用的 GPU。");
            else Add("JVM 原生库发生访问冲突（EXCEPTION_ACCESS_VIOLATION）", "请检查 hs_err 文件中的出错模块，尝试切换同一主版本的 Java。");
        }
        if (jvm.Contains("out of physical RAM", StringComparison.OrdinalIgnoreCase) ||
            jvm.Contains("Out of Memory Error", StringComparison.OrdinalIgnoreCase) ||
            jvm.Contains("insufficient memory", StringComparison.OrdinalIgnoreCase) ||
            Any("Could not reserve enough space", "Invalid maximum heap size"))
            Add("系统可用内存不足或 Java 无法预留指定的堆空间", "请确认使用了 64 位 Java，关闭高内存占用程序或适当调低游戏最大内存。");
        else if (Any("OutOfMemoryError", "Java heap space", "Direct buffer memory", "an out of memory error"))
            Add("游戏内存耗尽（OutOfMemoryError）", "请检查系统剩余内存，适当调高游戏最大内存，或降低资源包分辨率。");

        if (Any(".J9VMInternals.", "Open J9 is not supported", "OpenJ9 is incompatible"))
            Add("当前模组与 OpenJ9 不兼容", "请在「Java 管理」中切换为兼容的 HotSpot 运行时。");
        var version = Regex.Match(text, @"(?i)(?:class file (?:major )?version|unsupported major\.minor version)[ \t]+(\d{2,3})\b");
        if (version.Success && int.TryParse(version.Groups[1].Value, out var major) && major is >= 46 and <= 100)
        {
            var java = major - 44;
            if (Has("Unsupported class file major version") && !Has("UnsupportedClassVersionError"))
                Add($"当前加载器无法读取 Java {java} 字节码", "请核对游戏、模组和加载器支持的 Java 版本，必要时更新加载器。");
            else Add($"Java 版本过低，目标类文件需要 Java {java} 或更高版本", $"请在「版本设置」选择兼容的 Java {java}，或改用匹配当前游戏和 Java 的模组。");
        }
        else if (Any("UnsupportedClassVersionError", "Unsupported major.minor version", "Unsupported class file major version"))
            Add("Java 与游戏或模组的类文件版本不兼容", "请切换到该游戏与加载器支持的 Java 版本。");
        else if (Any("compatibility level JAVA_11 could not be set", "no such method: sun.misc.Unsafe.defineAnonymousClass"))
            Add("此模组需要兼容 Java 11 的运行环境", "请核对模组要求的 Java 版本与加载器的兼容范围。");
        else if (Any("NoSuchFieldException: ucp", "ClassNotFoundException: jdk.nashorn.api.scripting.NashornScriptEngineFactory",
                     "NoSuchMethodError: sun.security.util.ManifestEntryVerifier", "because module java.base does not export",
                     "Unable to make protected final java.lang.Class java.lang.ClassLoader.defineClass",
                     "ClassNotFoundException: java.lang.invoke.LambdaMetafactory", "ClassCastException: java.base/jdk",
                     "ClassCastException: class jdk.") || Has("does not export") && Has("to unnamed module"))
            Add("Java 版本过高或与旧版加载器不兼容", "请尝试启动器自动选择的 Java。旧版 Forge 通常需要兼容的 Java 8。");

        if (Any("Couldn't set pixel format", "Pixel format not accelerated", "GLFW error 65542", "The driver does not appear to support OpenGL"))
            Add("显卡驱动无法提供游戏要求的 OpenGL 环境", "请安装设备对应的显卡驱动，检查远程桌面或虚拟机是否启用了图形加速。");
        if (Has("Maybe try a lower resolution resourcepack?"))
            Add("资源包中的纹理超过了设备支持的尺寸", "请尝试降低资源包分辨率，或先停用最近添加的高清资源包。");
        if (Has("1282: Invalid operation") && (Any("OpenGL", "GL error") && Any("FATAL", "Exception", "crash")))
            Add("渲染过程中出现 OpenGL 1282 错误", "请先关闭光影，检查渲染模组与当前驱动的兼容性。");

        if (Has("Found multiple arguments for option fml.forgeVersion"))
            Add("一个版本配置中出现了多组 Forge 启动参数", "请在「自动安装」重新安装单一匹配版本的 Forge。");
        else if (Has("Cannot find launch target fmlclient") || Has("Invalid paths argument, contained no existing paths") &&
            Any(@"libraries\net\minecraftforge\fmlcore", "libraries/net/minecraftforge/fmlcore"))
            Add("Forge 或 NeoForge 核心文件不完整", "请先补全游戏文件，仍无法启动时再重新安装对应加载器。");
        if (Has("signer information does not match signer information of other classes in the same package"))
            Add("同一包中的类文件签名不一致", "请从原始来源重新获取相关模组和依赖，检查是否装入了多个不同版本。");
        if (Any("The directories below appear to be extracted jar files", "Extracted mod jars found"))
            Add("检测到被解压的模组文件", "请备份后将解压目录移出 mods，使用原始模组文件。");
        if (Has("ClassNotFoundException: org.spongepowered.asm.launch.MixinTweaker"))
            Add("缺少 MixinBootstrap 启动依赖", "请核对模组所需的 Mixin 引导组件和对应游戏版本。");
        if (Has("Invalid module name: '' is not a Java identifier"))
            Add("模组文件名无法生成有效的 Java 模块名", "请重新下载并保留原始文件名，避免文件名仅由数字和标点组成。");
        if (Has("maximum id range exceeded"))
            Add("模组注册的方块或物品超过版本 ID 上限", "请在备份存档后核对当前整合包的 ID 扩展要求和模组数量。");

        if (Has("Shaders Mod detected") && Has("OptiFine"))
        {
            mods.Add("OptiFine");
            Add("Shaders Mod 与 OptiFine 的光影功能冲突", "请停用独立的 Shaders Mod 后重试。");
        }
        else if (Has("OptiFine") && Has("ChunkManager$ProxyTicketManager.shouldForceTicks"))
        {
            mods.Add("OptiFine");
            Add("OptiFine 在载入世界时发生兼容性错误", "请备份存档并检查 OptiFine 所要求的 Forge 构建号。");
        }
        else if (Has("TRANSFORMER/net.optifine/net.optifine.reflect.Reflector.<clinit>") ||
            Has("OptiFine") && (Any("NoSuchMethodError", "has mods that were not found", "NoSuchFieldError") ||
                                Regex.IsMatch(text, @"(?im)^[ \t]*at (?:TRANSFORMER/[^/]+/)?(?:net\.)?optifine\.")))
        {
            mods.Add("OptiFine");
            Add("堆栈指向 OptiFine 与渲染组件或加载器不兼容", "请核对 OptiFine 支持的 Forge 构建号，暂时移除其他渲染模组后复测。");
        }

        // Only collect names from actual failure markers. A successful mod scan is not evidence.
        void AddMod(string hint)
        {
            var name = hint.Trim(' ', '\t', '\'', '"', ':', '.', '[', ']', '(', ')');
            if (mods.Count >= 12 || name.Length is < 2 or > 160 || IsFrameworkModToken(name) ||
                name.Equals("none", StringComparison.OrdinalIgnoreCase) || name.Equals("unknown", StringComparison.OrdinalIgnoreCase)) return;
            mods.Add(ResolveModHint(name, modIndex));
        }

        foreach (Match m in Regex.Matches(text, @"(?im)^[ \t]*Suspected Mods?:[ \t]*([^\r\n]{1,400})"))
        {
            foreach (var part in m.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var id = Regex.Match(part, @"\(([a-zA-Z0-9_\-]{2,100})\)");
                AddMod(id.Success ? id.Groups[1].Value : part.Split('(')[0]);
            }
        }
        foreach (Match m in Regex.Matches(text,
                     """(?i)(?:from mod(?:id)?|Mixin apply for mod|for modid|provided by|Caught exception from|Failed to create mod instance\.[ \t]+ModID)[ \t:="'\[]+([a-z0-9_.+\-]{2,160})"""))
        {
            AddMod(m.Groups[1].Value);
            if (mods.Count >= 12) break;
        }
        foreach (Match m in Regex.Matches(report, @"(?im)^[ \t]*(?:-- MOD[ \t]+([a-z0-9_\-]+)[ \t]+--|Mod File:[ \t]*(?:[^\r\n]{0,300}[/\\])?([^/\\\r\n]{1,160}\.jar))"))
            AddMod(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
        if (Any("MixinApplyError", "MixinTransformerError", "Critical injection failure", "Mixin prepare failed",
                "Mixin apply failed", "mixin.injection.throwables.", ".json] FAILED during"))
        {
            foreach (Match m in Regex.Matches(text, @"(?i)(?:in config \[|Mixin \[|Mixin (?:apply|prepare) failed[ \t]+)([a-z0-9_\-]{2,100})(?:\.mixins?)?\.json"))
                AddMod(m.Groups[1].Value);
            Add("模组 Mixin 注入失败" + ModSuffix(), "请核对相关模组的版本、前置和冲突提示，逐个停用后重试。");
        }

        if (Any("DuplicateModsFoundException", "Found a duplicate mod", "Found duplicate mods", "Duplicate mod ID",
                "ModResolutionException: Duplicate", "Multiple entries with same key: "))
        {
            foreach (Match m in Regex.Matches(text, @"(?im)^(?:[^\r\n]{0,220}duplicate[^\r\n]{0,200}?)([a-z0-9_+\-.]+\.jar)\b"))
                AddMod(m.Groups[1].Value);
            Add("存在重复的模组或注册项" + ModSuffix(), "请在模组管理中检查同一模组的多个版本，先停用多余副本。");
        }
        else if (Any("A potential solution has been determined", "确定了一种可能的解决方法", "Incompatible mods found!",
                     "ModResolutionException", "Missing or unsupported mandatory dependencies",
                     "Could not find required mod", "MissingModsException", "Mod resolution failed"))
        {
            var solution = ReadLoaderSolution(text);
            Add("缺少前置模组或模组版本与游戏及加载器不兼容", solution ??
                "请检查模组管理中的缺失前置与冲突提示，按当前游戏版本和加载器补装依赖。");
        }
        if (Has("Failed loading config file") || Any("TomlParseException", "ConfigLoadingException", "nightconfig.core.io.ParsingException"))
        {
            var invalid = Regex.Match(text, @"(?i)Failed loading config file[ \t]+(?:[^\r\n]{0,260}[/\\])?([^/\\\r\n]{1,100}\.(?:toml|json|cfg|yml|conf))\b");
            var file = invalid.Success ? $"「{invalid.Groups[1].Value}」" : "";
            var empty = Has("nightconfig.core.io.ParsingException: Not enough data available");
            Add(empty ? $"NightConfig 读取到不完整的模组配置{file}" : $"模组配置文件{file}无法解析",
                "请先备份对应配置，再移出有问题的单个文件，让模组重新生成。");
        }
        if (Has("Failed to create mod instance."))
            Add("加载器无法创建模组实例" + ModSuffix(), "请检查报错模组、对应前置和运行环境。");
        else if (Any("Caught exception from ", "due to errors, provided by ", "An exception was thrown, the game will display an error screen and halt.",
                     "Failure message: ", "Mod loading has failed"))
        {
            var failure = Regex.Match(text, @"(?im)^[ \t]*Failure message:[ \t]+([^\r\n]{1,180})");
            Add("模组加载失败" + ModSuffix(), failure.Success ? "加载器提示：" + LogText.Sanitize(failure.Groups[1].Value)
                : "请检查相关模组的加载要求和版本号，再逐个停用后复测。");
        }

        AddWorldLocation(report, Add);
        if (mods.Count == 0 && modIndex.Count > 0)
            foreach (var culprit in AnalyzeStacktraceCulpritMods(report.Length > 0 ? report : signal, modIndex)) mods.Add(culprit);

        if (causes.Count == 0 && mods.Count > 0)
            Add("异常堆栈中出现了相关模组" + ModSuffix(), "请在模组管理中逐个停用相关模组进行排查。");
        if (causes.Count == 0 && report.Length + debug.Length + jvm.Length == 0 && signal.Length is > 0 and < 100 &&
            !Any("at net.", "INFO]"))
            Add("游戏在输出完整日志前退出", "请检查 Java 路径和启动参数，使用「测试启动」查看进程输出。");
        if (causes.Count == 0)
            Add("游戏进程异常退出，暂时无法确定原因", "请查看实时日志或导出诊断包，检查异常前后的完整堆栈。");
        return Result();

        string ModSuffix() => mods.Count > 0 ? $"（可能相关：{string.Join("、", mods.Take(3))}）" : "";
    }

    private static string FilterCrashInput(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        // Chat and command echoes can contain arbitrary error text.
        if (!input.Contains("[CHAT]", StringComparison.OrdinalIgnoreCase) &&
            !input.Contains("[System] [", StringComparison.OrdinalIgnoreCase)) return input;
        var clean = new StringBuilder(input.Length);
        using var reader = new StringReader(input);
        while (reader.ReadLine() is { } line)
            if (!line.Contains("[CHAT]", StringComparison.OrdinalIgnoreCase) && !line.Contains("[System] [", StringComparison.OrdinalIgnoreCase))
                clean.AppendLine(line);
        return clean.ToString();
    }

    private static string? ReadLoaderSolution(string log)
    {
        using var input = new StringReader(log);
        var lines = new List<string>(4);
        var inSolution = false;
        while (input.ReadLine() is { } line)
        {
            if (!inSolution)
            {
                inSolution = line.Contains("A potential solution has been determined", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("确定了一种可能的解决方法", StringComparison.Ordinal);
                continue;
            }
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            if (trimmed[0] is not ('-' or '*' or '•')) break;
            var safe = LogText.Sanitize(trimmed);
            lines.Add(safe[..Math.Min(220, safe.Length)]);
            if (lines.Count == 4) break;
        }
        return lines.Count == 0 ? null : "加载器建议\n" + string.Join('\n', lines);
    }

    private static void AddWorldLocation(string report, Action<string, string> add)
    {
        foreach (var entity in new[] { false, true })
        {
            var header = entity ? "-- Entity being ticked --" : "-- Block being ticked --";
            var label = entity ? "Entity's Exact location" : "Block location";
            var coordinates = Regex.Match(report, "(?im)^[ \\t]*" + label +
                @":[ \t]*(?:World:[ \t]*)?\(?(-?\d{1,10}(?:\.\d{1,6})?,[ \t]*-?\d{1,10}(?:\.\d{1,6})?,[ \t]*-?\d{1,10}(?:\.\d{1,6})?)");
            if (!coordinates.Success && !report.Contains(header, StringComparison.OrdinalIgnoreCase) &&
                (entity || !report.Contains("-- Block entity being ticked --", StringComparison.OrdinalIgnoreCase))) continue;
            var target = Regex.Match(report, entity ? @"(?im)^[ \t]*Entity Type:[ \t]*([a-z0-9_.\-]+:[a-z0-9_./\-]+)"
                : @"(?im)^[ \t]*Block:[ \t]*(?:Block\{)?([a-z0-9_.\-]+:[a-z0-9_./\-]+)");
            var id = target.Success && target.Length <= 128 ? $" {target.Groups[1].Value}" : "";
            var location = coordinates.Success ? $"（{coordinates.Groups[1].Value}）" : "";
            add($"存档中的{(entity ? "实体" : "方块")}{id}{location}触发了更新错误", "请先备份存档，再检查该位置的实体、方块及其所属模组。");
        }
    }

    private static Dictionary<string, string> BuildCrashModIndex(
        string? crashReport, string? debugLog, IReadOnlyCollection<string>? installedModFiles)
    {
        var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Register(string key, string display)
        {
            var norm = NormalizeModKey(key);
            if (norm.Length is >= 3 and <= 240 && index.Count < 8192 && !IsFrameworkModToken(norm))
                index.TryAdd(norm, display);
        }

        if (installedModFiles is not null)
        {
            foreach (var jar in installedModFiles)
            {
                var baseName = Path.GetFileNameWithoutExtension(jar);
                var primary = baseName.Split(['-', '_', '+'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? baseName;
                if (primary.Length >= 4 && primary.ToLowerInvariant() is not ("more" or "better" or "simple" or "extra"))
                    Register(primary, jar);
                var versionStart = Regex.Match(baseName, @"[+_\-](?:mc)?\d", RegexOptions.IgnoreCase);
                if (versionStart.Success) Register(baseName[..versionStart.Index], jar);
                Register(baseName, jar);
            }
        }
        if (!string.IsNullOrWhiteSpace(crashReport))
        {
            // Fabric mod table lines: "\t\tsodium: Sodium 0.6.0"
            foreach (Match m in Regex.Matches(crashReport, @"^[ \t]{2,}([a-z][a-z0-9_\-]{2,}):[ \t]+([^\r\n]{1,140})", RegexOptions.Multiline))
                Register(m.Groups[1].Value, $"{m.Groups[2].Value.Trim()} ({m.Groups[1].Value})");
        }
        if (!string.IsNullOrWhiteSpace(debugLog))
        {
            foreach (Match m in Regex.Matches(debugLog, @"valid mod file[ \t]+([^\s\\/:]+\.jar)[ \t]+with[ \t]+\{([^}\r\n]{1,512})\}", RegexOptions.IgnoreCase))
            {
                var jar = m.Groups[1].Value.Trim();
                foreach (var id in m.Groups[2].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    Register(id, jar);
            }
        }
        return index;
    }

    private static IEnumerable<string> AnalyzeStacktraceCulpritMods(string logText, Dictionary<string, string> modIndex)
    {
        var hits = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(logText)) return hits;

        // Only inspect the stacktrace region before "-- System Details --"
        var sysIdx = logText.IndexOf("-- System Details --", StringComparison.OrdinalIgnoreCase);
        var slice = sysIdx > 0 ? logText[..sysIdx] : logText;

        foreach (Match m in Regex.Matches(slice, @"^[ \t]*at[ \t]+(?:[A-Za-z0-9_.\-/]+/)?([a-z][a-z0-9_]+(?:\.[a-z0-9_]+){1,4})\.[A-Z]", RegexOptions.Multiline))
        {
            var pkg = m.Groups[1].Value;
            if (pkg.StartsWith("java.", StringComparison.Ordinal) || pkg.StartsWith("javax.", StringComparison.Ordinal)
                || pkg.StartsWith("sun.", StringComparison.Ordinal) || pkg.StartsWith("jdk.", StringComparison.Ordinal)
                || pkg.StartsWith("net.minecraft.", StringComparison.Ordinal) || pkg.StartsWith("com.mojang.", StringComparison.Ordinal)
                || pkg.StartsWith("net.minecraftforge.", StringComparison.Ordinal) || pkg.StartsWith("net.neoforged.", StringComparison.Ordinal)
                || pkg.StartsWith("net.fabricmc.", StringComparison.Ordinal) || pkg.StartsWith("org.spongepowered.", StringComparison.Ordinal)
                || pkg.StartsWith("org.lwjgl.", StringComparison.Ordinal) || pkg.StartsWith("io.netty.", StringComparison.Ordinal)
                || pkg.StartsWith("com.google.", StringComparison.Ordinal) || pkg.StartsWith("org.apache.", StringComparison.Ordinal))
                continue;

            foreach (var seg in pkg.Split('.'))
            {
                if (seg is "com" or "net" or "org" or "io" or "me" or "dev" or "mod" or "mods" or "mc" or "minecraft" or "client" or "common" or "core" or "api" or "impl" or "mixin")
                    continue;
                var norm = NormalizeModKey(seg);
                if (norm.Length < 3) continue;
                if (modIndex.TryGetValue(norm, out var exact))
                {
                    hits.Add(exact);
                    if (hits.Count >= 4) return hits;
                }
            }
        }
        return hits;
    }

    private static string ResolveModHint(string rawHint, Dictionary<string, string> modIndex)
    {
        var norm = NormalizeModKey(rawHint);
        if (modIndex.TryGetValue(norm, out var exact)) return exact;
        if (norm.Length < 4) return rawHint;
        var matches = modIndex.Where(pair => pair.Key.StartsWith(norm, StringComparison.OrdinalIgnoreCase) &&
            (pair.Key.Length == norm.Length || char.IsDigit(pair.Key[norm.Length])))
            .Select(pair => pair.Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : rawHint;
    }

    private static string NormalizeModKey(string raw) =>
        Regex.Replace(raw.Replace(".jar", "", StringComparison.OrdinalIgnoreCase), @"[\s_\-\.]+", "").ToLowerInvariant();

    private static bool IsFrameworkModToken(string token) => token.Trim().ToLowerInvariant() is
        "minecraft" or "forge" or "neoforge" or "fabric" or "fabricloader" or "fabric-loader" or "quilt_loader" or "java" or "fml" or "modlauncher";

}
