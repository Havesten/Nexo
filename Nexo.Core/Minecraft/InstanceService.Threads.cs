using System.Diagnostics;
using System.Globalization;
using System.Text;
using Nexo.Core.Diagnostics;

namespace Nexo.Core.Minecraft;

public sealed partial class InstanceService
{
    private static string? JstackPath(string javaPath) =>
        Path.IsPathFullyQualified(javaPath) && Path.GetDirectoryName(javaPath) is { } folder
            ? Path.Combine(folder, OperatingSystem.IsWindows() ? "jstack.exe" : "jstack")
            : null;

    // Only the JDK belonging to this running game can request its own Java thread listing.
    public async Task<string> CaptureGameThreadsAsync(Guid sessionId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!_running.TryGetValue(sessionId, out var game) || game.Process.HasExited)
            throw new InvalidOperationException("游戏已退出。");
        var executable = JstackPath(game.Process.StartInfo.FileName);
        if (!game.Session.CanCaptureThreads || executable is null || !File.Exists(executable))
            throw new InvalidOperationException("当前 Java 未提供 jstack 工具。");

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(TimeSpan.FromSeconds(15));
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        start.ArgumentList.Add(game.Session.ProcessId.ToString(CultureInfo.InvariantCulture));
        using var tool = new Process { StartInfo = start };
        if (game.Process.HasExited || !tool.Start()) throw new InvalidOperationException("无法读取游戏线程。");
        try
        {
            var output = ReadThreadTextAsync(tool.StandardOutput, lifetime.Token);
            var error = ReadThreadTextAsync(tool.StandardError, lifetime.Token);
            await Task.WhenAll(tool.WaitForExitAsync(lifetime.Token), output, error).ConfigureAwait(false);
            if (tool.ExitCode != 0 || output.Result.Length == 0)
                throw new InvalidOperationException(error.Result.Trim() is { Length: > 0 } message
                    ? message[..Math.Min(message.Length, 200)] : "未能读取游戏线程。");
            return output.Result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("读取游戏线程超时。");
        }
        finally
        {
            try { if (!tool.HasExited) tool.Kill(true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }

    private static async Task<string> ReadThreadTextAsync(StreamReader reader, CancellationToken ct)
    {
        var text = new StringBuilder();
        await foreach (var line in LogText.ReadLinesAsync(reader, ct: ct).ConfigureAwait(false))
        {
            if (text.Length < 8 * 1024 * 1024) text.AppendLine(line);
        }
        return text.ToString();
    }
}
