using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;
using Xunit;

namespace Nexo.Tests;

public sealed partial class NexoCoreTests
{
    [Theory]
    [InlineData("Manually triggered debug crash", "调试崩溃")]
    [InlineData("Unable to make protected final java.lang.Class java.lang.ClassLoader.defineClass", "Java 版本过高")]
    [InlineData("Unsupported major.minor version 52.0", "Java 8")]
    [InlineData("java.lang.UnsupportedClassVersionError: class file version 60.0", "Java 16")]
    [InlineData("Unsupported class file major version 66", "Java 22")]
    [InlineData("java.lang.ClassCastException: class jdk.internal", "Java 版本过高")]
    [InlineData("java.lang.IllegalArgumentException: The requested compatibility level JAVA_11 could not be set", "Java 11")]
    [InlineData("Could not reserve enough space for 1048576KB object heap", "无法预留")]
    [InlineData("OpenJ9 is incompatible", "OpenJ9")]
    [InlineData("Invalid module name: '' is not a Java identifier", "文件名")]
    [InlineData("Extracted mod jars found, loading will NOT continue", "解压")]
    [InlineData("java.lang.ClassNotFoundException: org.spongepowered.asm.launch.MixinTweaker", "MixinBootstrap")]
    [InlineData("Found multiple arguments for option fml.forgeVersion, but you asked for only one", "多组 Forge")]
    [InlineData("Invalid paths argument, contained no existing paths libraries/net/minecraftforge/fmlcore", "核心文件不完整")]
    [InlineData("signer information does not match signer information of other classes in the same package", "签名")]
    [InlineData("maximum id range exceeded", "ID 上限")]
    [InlineData("Shaders Mod detected. Please remove it, OptiFine has built-in support for shaders.", "Shaders Mod")]
    [InlineData("java.lang.NoSuchMethodError: ChunkManager$ProxyTicketManager.shouldForceTicks(J)Z\nOptiFine", "载入世界")]
    [InlineData("Maybe try a lower resolution resourcepack?", "纹理")]
    [InlineData("[FATAL] OpenGL error 1282: Invalid operation", "OpenGL 1282")]
    [InlineData("Failed to create mod instance. ModID: snow_golem", "snow_golem")]
    [InlineData("Failure message: bad load", "模组加载失败")]
    [InlineData("Duplicate mod ID: test", "重复")]
    [InlineData("Mixin apply failed iris.mixins.json", "iris")]
    public void CrashAnalysisIdentifiesLoaderAndRuntimeFailures(string report, string hint)
    {
        var result = InstanceService.AnalyzeCrashLogs("", report, null);
        Assert.Contains(result.Causes, cause => cause.Contains(hint));
        Assert.NotEmpty(result.Suggestions);
        Assert.Equal(result.Causes[0], result.Summary);
    }

    [Fact]
    public void CrashAnalysisKeepsEvidenceForConfigurationModAndWorldWithoutFullPaths()
    {
        var result = InstanceService.AnalyzeCrashLogs("", """
            ---- Minecraft Crash Report ----
            -- MOD flywheel --
            Mod File: C:\Users\someone\mods\flywheel-1.21.jar
            Failed loading config file C:\Users\someone\config\flywheel.toml of type CLIENT
            com.electronwill.nightconfig.core.io.ParsingException: Not enough data available
            -- Block entity being ticked --
                Block: Block{create:shaft}
                Block location: World: (-112,65,123), Chunk: (1,1)
            -- Entity being ticked --
                Entity Type: minecraft:chicken (net.minecraft.Chicken)
                Entity's Exact location: 120.5, 65.00, -13.1
            """, null, installedModFiles: ["flywheel-1.21.jar"]);
        Assert.Equal("flywheel-1.21.jar", Assert.Single(result.RelatedMods));
        Assert.Contains(result.Causes, x => x.Contains("NightConfig") && x.Contains("flywheel.toml"));
        Assert.Contains(result.Causes, x => x.Contains("create:shaft") && x.Contains("-112,65,123"));
        Assert.Contains(result.Causes, x => x.Contains("minecraft:chicken") && x.Contains("120.5, 65.00, -13.1"));
        Assert.DoesNotContain("someone", string.Join(" ", result.Causes));
    }

    [Fact]
    public void CrashAnalysisFiltersSuccessMessagesChatAndLoadedDriverLibraries()
    {
        var result = InstanceService.AnalyzeCrashLogs("""
            [INFO] [CHAT] java.lang.OutOfMemoryError: Java heap space
            [INFO] [CHAT] Mixin apply failed foo.json
            [Render thread/INFO] OpenGL initialized
            [INFO] Found valid mod file demo.jar with {demo}
            [INFO] Loading Mod File: Flywheel.jar
            [INFO] Loading net.optifine.CustomColors
            """, null, "# EXCEPTION_ACCESS_VIOLATION\n# C [other.dll]\nLibraries: nvoglv64.dll\n");
        Assert.Empty(result.RelatedMods);
        Assert.Single(result.Causes);
        Assert.Contains("原生库", result.Summary);
        Assert.DoesNotContain("NVIDIA", result.Summary);
        var noLogs = InstanceService.AnalyzeCrashLogs("", null, null);
        Assert.Contains("没有可供分析的日志", noLogs.Summary);
        var shortLog = InstanceService.AnalyzeCrashLogs("Unexpected short exit", null, null);
        Assert.Contains("完整日志前退出", shortLog.Summary);
    }

    [Theory]
    [InlineData("A potential solution has been determined, this may resolve your problem:")]
    [InlineData("确定了一种可能的解决方法，这样做可能会解决你的问题：")]
    public void CrashAnalysisSurfacesOnlyBoundedRedactedLoaderGuidance(string header)
    {
        var result = InstanceService.AnalyzeCrashLogs(header + """

             - Install fabric-api 0.116.19
             - Upgrade example (token=secret-value)
            More details:
             - unrelated
            """, null, null);
        var suggestion = Assert.Single(result.Suggestions);
        Assert.Contains("fabric-api 0.116.19", suggestion);
        Assert.Contains("Upgrade example", suggestion);
        Assert.DoesNotContain("secret-value", suggestion);
        Assert.DoesNotContain("unrelated", suggestion);
    }

    [Fact]
    public async Task CrashAnalysisReadsSessionHeadersAndTailsAndSkipsOtherProcess()
    {
        var started = DateTimeOffset.UtcNow;
        var session = new GameProcessInfo(Guid.NewGuid(), Guid.NewGuid(), 123, GameProcessState.Crashed, started);
        var dir = Directory.CreateDirectory(Path.Combine(_tempRoot, "session"));
        var logs = dir.CreateSubdirectory("logs");
        var pad = string.Concat(Enumerable.Repeat("padding\n", 35000));
        File.WriteAllText(Path.Combine(dir.FullName, "hs_err_pid123.log"), "# EXCEPTION_ACCESS_VIOLATION\n# C [ig9icd64.dll+0x100]\n" + pad);
        File.WriteAllText(Path.Combine(dir.FullName, "hs_err_pid124.log"), "# EXCEPTION_ACCESS_VIOLATION\n# C [atio6axx.dll+0x10]\n");
        File.WriteAllText(Path.Combine(logs.FullName, "latest.log"), "Extracted mod jars found\n" + pad + "Mixin apply failed foo.json\n");
        var old = Path.Combine(logs.FullName, "debug.log");
        File.WriteAllText(old, "java.lang.OutOfMemoryError");
        File.SetLastWriteTimeUtc(old, started.UtcDateTime.AddSeconds(-30));
        var result = await InstanceService.AnalyzeSessionFilesAsync(session, dir.FullName, null, default);
        Assert.Contains("Intel", result.Summary);
        Assert.Contains(result.Causes, s => s.Contains("解压"));
        Assert.Contains(result.Causes, s => s.Contains("Mixin"));
        Assert.DoesNotContain(result.Causes, s => s.Contains("AMD") || s.Contains("OutOfMemoryError"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            InstanceService.AnalyzeSessionFilesAsync(session, dir.FullName, null, new(true)));
    }
}
