using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Nexo.Core.Configuration;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Accounts;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Java;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Storage;

namespace Nexo.Core.Minecraft;

public sealed partial class InstanceService
{
    internal static string ResolveWindowTitle(VersionSetup setup, GlobalLaunchSettings launch) =>
        !string.IsNullOrWhiteSpace(setup.WindowTitle) ? setup.WindowTitle :
        setup.KeepOriginalWindowTitle ? "" : launch.DefaultWindowTitle ?? "";

    internal static bool HasExplicitInitialMemory(VersionSetup setup, GlobalLaunchSettings launch)
    {
        var userArgs = string.IsNullOrWhiteSpace(setup.JvmPrefixArgs) ? launch.DefaultJvmPrefixArgs : setup.JvmPrefixArgs;
        return userArgs?.Contains("-Xms", StringComparison.OrdinalIgnoreCase) == true &&
            SplitCommandLineArgs(userArgs).Any(a => a.StartsWith("-Xms", StringComparison.OrdinalIgnoreCase));
    }

    internal static int ResolveInitialMemory(VersionSetup setup, GlobalLaunchSettings launch, int maxMb)
    {
        if (HasExplicitInitialMemory(setup, launch)) return 0;
        if (launch.LockMemory) return maxMb;
        var initial = setup.MemoryMode switch
        {
            MemoryAllocationMode.Custom => setup.InitialMemoryMb ?? 0,
            MemoryAllocationMode.FollowGlobal when launch.DefaultMemoryMode == MemoryAllocationMode.Custom => launch.DefaultInitialMemoryMb,
            _ => 0
        };
        return Math.Clamp(initial, 0, maxMb);
    }

    internal static string ResolveJavaExecutable(string executablePath, bool useJavaExe)
    {
        if (!OperatingSystem.IsWindows()) return executablePath;
        var file = Path.GetFileName(executablePath);
        if (!file.Equals("java.exe", StringComparison.OrdinalIgnoreCase)
            && !file.Equals("javaw.exe", StringComparison.OrdinalIgnoreCase)) return executablePath;
        var preferred = Path.Combine(Path.GetDirectoryName(executablePath) ?? "", useJavaExe ? "java.exe" : "javaw.exe");
        return File.Exists(preferred) ? preferred : executablePath;
    }

    private static string TrailingSlash(string folder) =>
        Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar;

    [GeneratedRegex(@"\{[a-zA-Z_]+\}", RegexOptions.CultureInvariant)]
    private static partial Regex LaunchPlaceholder();

    internal static string ExpandLaunchText(string template, GameInstance inst, GameAccount account, string javaPath,
        string root, string gameDir, ProcessStartInfo? command = null, bool includeTime = true, string? launcherId = null)
    {
        var now = DateTime.Now;
        var version = typeof(InstanceService).Assembly.GetName().Version ?? new Version(4, 0, 0);
        return LaunchPlaceholder().Replace(template, match =>
        {
            var key = match.Value[1..^1].ToLowerInvariant();
            var value = key switch
            {
                "launcher" => "Nexo",
                "identify" => launcherId,
                "launcher_version" or "pcl_version" => version.ToString(3),
                "launcher_version_code" or "pcl_version_code" => (version.Major * 10000 + version.Minor * 100 + version.Build).ToString(),
                "launcher_version_branch" or "pcl_version_branch" => "Release",
                "path" => TrailingSlash(AppContext.BaseDirectory),
                "path_with_name" => Environment.ProcessPath ?? "",
                "path_temp" => TrailingSlash(NexoPaths.CacheDirectory),
                "java" => TrailingSlash(Path.GetDirectoryName(javaPath) ?? ""),
                "minecraft" => TrailingSlash(root),
                "version_path" or "verpath" => TrailingSlash(inst.Directory),
                "version_indie" or "verindie" => TrailingSlash(gameDir),
                "name" or "vername" => inst.Name,
                "version" => inst.GameVersion.ToLowerInvariant() is "unknown" or "old" or "pending" ? inst.Name : inst.GameVersion,
                "user" or "username" => account.Username,
                "uuid" => account.Uuid.ToLowerInvariant(),
                "login" => account.IsMicrosoftProfile ? "正版" : "",
                "date" when includeTime => now.ToString("yyyy/MM/dd"),
                "time" when includeTime => now.ToString("HH:mm:ss"),
                _ => null
            };
            if (value is null) return match.Value;
            if (command is null) return value;
            // Delayed expansion keeps a downloaded instance name or a path containing '&' from becoming a command.
            var variable = "NEXO_VALUE_" + key.ToUpperInvariant();
            command.Environment[variable] = value;
            return "!" + variable + "!";
        });
    }

    private static async Task<string?> ResolveLauncherIdAsync(string? title, VersionSetup setup, GlobalLaunchSettings launch,
        CancellationToken ct)
    {
        static bool NeedsId(string? value) => value?.Contains("{identify}", StringComparison.OrdinalIgnoreCase) == true;
        if (!NeedsId(title) && !NeedsId(setup.PreLaunchCommand) && !NeedsId(launch.PreLaunchCommand)) return null;
        // Reuse the local launcher identifier already shown in Tools. No machine or account identifiers.
        return (await LauncherTools.UpdateStateAsync(ct: ct).ConfigureAwait(false)).LauncherId.ToString("N");
    }

    internal async Task RunPreLaunchCommandsAsync(GameInstance instance, GameAccount player, string java,
        string minecraftRoot, string gameDir, VersionSetup setup, GlobalLaunchSettings launch,
        Action<string>? report, CancellationToken ct, string? launcherId = null)
    {
        launcherId ??= await ResolveLauncherIdAsync(null, setup, launch, ct).ConfigureAwait(false);
        foreach (var (scope, text, wait) in new[]
        {
            ("全局", launch.PreLaunchCommand, launch.WaitPreLaunchCommand),
            ("版本", setup.PreLaunchCommand, setup.WaitPreLaunchCommand)
        })
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(text)) continue;
            report?.Invoke($"正在执行{scope}启动前命令…");
            var info = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                WorkingDirectory = minecraftRoot, UseShellExecute = false, CreateNoWindow = true
            };
            var expanded = ExpandLaunchText(text, instance, player, java, minecraftRoot, gameDir, info, launcherId: launcherId);
            var delayed = expanded != text ? "/v:on " : "";
            info.Arguments = $"/d {delayed}/s /c \"{expanded}\"";
            try
            {
                using var process = Process.Start(info);
                if (process is null || !wait) continue;
                try { await process.WaitForExitAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    try
                    {
                        if (!process.HasExited) process.Kill(entireProcessTree: true);
                        await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { }
                    throw;
                }
                if (process.ExitCode != 0) _diag.Record("WARN", "Launch", $"{scope}启动前命令退出码为 {process.ExitCode}");
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
            {
                _diag.Record("WARN", "Launch", $"无法执行{scope}启动前命令（{ex.GetType().Name}）");
                report?.Invoke($"{scope}启动前命令执行失败，正在继续启动游戏。");
            }
        }
    }

    internal static void SyncPreLaunchOptionsTxt(string gameDir, string mcVersion, WindowResolutionMode mode,
        bool autoLanguage, string language, DateTime gameRelease = default)
    {
        if (!autoLanguage && mode == WindowResolutionMode.Default) return;
        if (new DirectoryInfo(gameDir).LinkTarget is not null) return;
        var optionsPath = Path.Combine(gameDir, "options.txt");
        var yosbr = false;
        if (autoLanguage && !File.Exists(optionsPath))
        {
            var config = Path.Combine(gameDir, "config");
            var folder = Path.Combine(config, "yosbr");
            var candidate = Path.Combine(folder, "options.txt");
            if (File.Exists(candidate))
            {
                if (new DirectoryInfo(config).Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    new DirectoryInfo(folder).Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
                optionsPath = candidate;
                yosbr = true;
            }
        }
        var temp = optionsPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(gameDir);
            var info = new FileInfo(optionsPath);
            if (info.Exists && (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.Length > 8 * 1024 * 1024)) return;
            var lines = info.Exists ? File.ReadAllLines(optionsPath, new UTF8Encoding(false, true)).ToList() : [];
            var changed = false;
            string? Read(string key)
            {
                var prefix = key + ":";
                return lines.FindLast(line => line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))?[prefix.Length..];
            }
            void Write(string key, string value)
            {
                var prefix = key + ":";
                var line = prefix + value;
                var first = lines.FindIndex(l => l.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                if (first < 0) lines.Add(line);
                else
                {
                    if (lines[first] == line && lines.FindIndex(first + 1,
                        l => l.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) < 0) return;
                    lines.RemoveAll(l => l.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                    lines.Insert(first, line);
                }
                changed = true;
            }

            if (autoLanguage)
            {
                var release = MinecraftVersionHelper.TryParseReleaseNumbers(mcVersion, out var major, out var minor, out _);
                var knownDate = gameRelease.Year > 2000;
                var beforeLanguages = knownDate ? gameRelease.Date <= new DateTime(2011, 11, 18)
                    : release && major == 1 && minor < 1;
                var legacyCase = knownDate ? gameRelease.Date >= new DateTime(2012, 1, 12) &&
                    gameRelease.Date <= new DateTime(2016, 6, 8) : release && major == 1 && minor < 11;
                if (beforeLanguages)
                {
                    if (Read("lang") is not null) Write("lang", "none");
                }
                else
                {
                    var current = Read("lang");
                    var useDefault = yosbr || string.IsNullOrWhiteSpace(current) || current.Equals("none", StringComparison.OrdinalIgnoreCase)
                        || !Directory.Exists(Path.Combine(gameDir, "saves"));
                    var code = (useDefault ? LauncherLanguage.Resolve(language).Code : current)!.Trim().Replace('-', '_').ToLowerInvariant();
                    if (code is "zh_hans" or "zh") code = "zh_cn";
                    if (code == "zh_hant") code = "zh_tw";
                    if (Regex.IsMatch(code, @"^[a-z]{2,5}(_[a-z0-9]{2,5})?$", RegexOptions.CultureInvariant))
                    {
                        var split = code.IndexOf('_');
                        if (legacyCase && split > 0)
                            code = code[..(split + 1)] + code[(split + 1)..].ToUpperInvariant();
                        Write("lang", code);
                        if (useDefault && code.Split('_')[0] is "zh" or "ja" or "ko") Write("forceUnicodeFont", "true");
                    }
                }
            }
            if (mode != WindowResolutionMode.Default) Write("fullscreen", mode == WindowResolutionMode.Fullscreen ? "true" : "false");
            if (!changed) return;
            File.WriteAllLines(temp, lines, new UTF8Encoding(false));
            var currentFile = new FileInfo(optionsPath);
            if (currentFile.Exists != info.Exists || currentFile.LinkTarget is not null ||
                currentFile.Exists && (info.LastWriteTimeUtc != currentFile.LastWriteTimeUtc || info.Length != currentFile.Length)) return;
            File.Move(temp, optionsPath, info.Exists);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException) { }
        finally { try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }
}
