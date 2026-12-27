using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Java;
using Nexo.Core.Java;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    private async Task<string> ServerJavaAsync(GameInstance game, ServerBuildOptions options, CancellationToken ct)
    {
        if (!Enum.IsDefined(options.JavaMode)) throw new ArgumentException("Java 选择无效。");
        if (options.JavaMode == ServerJavaMode.System) return "java";
        var custom = options.JavaMode == ServerJavaMode.Custom;
        if (custom && (options.JavaPath is not { Length: > 0 } path || !Path.IsPathFullyQualified(path)
            || !File.Exists(path) || Path.GetFileName(path).ToLowerInvariant() is not ("java.exe" or "javaw.exe")))
            throw new ArgumentException("请选择 Java 的可执行文件。");
        var java = _java ?? new JavaManagerService(_http);
        var setup = await _versionSettings.GetAsync(game.Id, ct).ConfigureAwait(false);
        var requirements = await JavaLaunchRequirements.ReadAsync(game.MinecraftRoot(""), Path.GetFileName(game.Directory),
            game.GameVersion, game.Loaders, ct).ConfigureAwait(false);
        JavaRuntimeInfo runtime;
        if (custom)
        {
            runtime = await java.ResolveBestForInstanceAsync(game.GameVersion, game.Loaders, options.JavaPath, ct).ConfigureAwait(false)
                ?? throw new InvalidDataException("无法识别所选 Java。");
            if (!requirements.Matches(runtime)) throw new ArgumentException("请选择 " + requirements.Describe() + "。");
        }
        else runtime = await requirements.SelectAsync(java, game, setup, false, ct).ConfigureAwait(false);
        return InstanceService.ResolveJavaExecutable(runtime.ExecutablePath, true);
    }

    internal static string[] ServerArguments(ServerBuildOptions options, bool protection)
    {
        var input = options.JvmArgs?.Trim() ?? "";
        if (input.Length > 4096 || input.Any(char.IsControl) || input.Count(c => c == '"') % 2 != 0)
            throw new ArgumentException("JVM 参数过长或引号不完整。");
        var args = InstanceService.SplitCommandLineArgs(input);
        foreach (var arg in args)
        {
            if (!(arg.StartsWith("-X", StringComparison.Ordinal) || arg.StartsWith("-D", StringComparison.Ordinal) ||
                arg.StartsWith("--add-opens=", StringComparison.Ordinal) || arg.StartsWith("--add-exports=", StringComparison.Ordinal) ||
                arg.StartsWith("--add-modules=", StringComparison.Ordinal) || arg is "-ea" or "-da" or "-server") ||
                arg.StartsWith("-Xmx", StringComparison.OrdinalIgnoreCase) || arg.StartsWith("-Xrun", StringComparison.OrdinalIgnoreCase) ||
                arg.StartsWith("-Dlog4j", StringComparison.OrdinalIgnoreCase) || arg.IndexOfAny(['"', '%', '\'', '<', '>', '|', '&', '^', '\0']) >= 0 ||
                arg.EndsWith('\\'))
                throw new ArgumentException("请检查 JVM 参数，最大内存请在上方设置。");
        }
        args.Insert(0, $"-Xmx{options.MemoryMb}M");
        if (protection) args.Add("-javaagent:nexo-fix.jar=1,0,,default,,");
        return [..args];
    }

    internal static async Task WriteServerScriptsAsync(string stage, ServerLaunchCommand entry, string java,
        string[] args, CancellationToken ct)
    {
        // Keep local Java paths out of portable shell scripts. Forge's @-file takes JVM
        // settings before its generated, platform-specific class path.
        if (java.Contains('"') || java.Any(char.IsControl)) throw new InvalidDataException("Java 路径无效。");
        var batJava = java == "java" ? java : "\"" + java.Replace("%", "%%") + "\"";
        var win = string.Join(' ', args.Select(arg => "\"" + arg + "\"")) + " ";
        var unix = string.Join(' ', args.Select(arg => "'" + arg + "'")) + " ";
        if (entry.Windows.StartsWith("@user_jvm_args.txt ", StringComparison.Ordinal))
        {
            var jvm = string.Join('\n', args.Select(arg => "\"" + arg.Replace("\\", "\\\\") + "\"")) + "\n";
            await File.WriteAllTextAsync(Path.Combine(stage, "user_jvm_args.txt"), jvm, ct).ConfigureAwait(false);
            win = unix = "";
        }
        var batch = "@echo off\r\nsetlocal DisableDelayedExpansion\r\nchcp 65001 >nul\r\ncd /d \"%~dp0\" || exit /b 1\r\n" +
            $"{batJava} {win}{entry.Windows} nogui\r\nset \"rc=%errorlevel%\"\r\nif not \"%rc%\"==\"0\" pause\r\nexit /b %rc%\r\n";
        var shell = $"#!/bin/sh\ncd \"$(dirname \"$0\")\" || exit 1\nexec java {unix}{entry.Unix ?? entry.Windows} nogui\n";
        await File.WriteAllTextAsync(Path.Combine(stage, "start.bat"), batch, ct).ConfigureAwait(false);
        var path = Path.Combine(stage, "start.sh");
        await File.WriteAllTextAsync(path, shell, ct).ConfigureAwait(false);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.UserExecute);
    }
}
