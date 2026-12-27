using System.IO.Compression;
using System.Text;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Diagnostics;

namespace Nexo.Core.Minecraft;

public sealed partial class InstanceService
{
    private enum ReportSource { Other, Game, Launcher, Debug, Crash, Java, ModList }

    private static ReportSource ClassifyReport(string filename)
    {
        var name = filename.ToLowerInvariant();
        if (name.StartsWith("hs_err", StringComparison.Ordinal)) return ReportSource.Java;
        if (name.StartsWith("crash-", StringComparison.Ordinal) && name != "crash-analysis.txt") return ReportSource.Crash;
        if (name.Contains("启动器日志", StringComparison.Ordinal)) return ReportSource.Launcher;
        return name switch
        {
            "latest.log" or "latest log.txt" => ReportSource.Game,
            "debug.log" or "debug log.txt" => ReportSource.Debug,
            "游戏崩溃前的输出.log" or "游戏崩溃前的输出.txt" or "rawoutput.log" or "log1.txt" or "log-ce1.log" => ReportSource.Launcher,
            "mods-list.txt" => ReportSource.ModList,
            _ => ReportSource.Other
        };
    }

    // Imported reports are independent of the selected instance. Never extract
    // archive paths or blend another game's logs into the selected game's records.
    internal static async Task<CrashAnalysis?> AnalyzeDroppedReportAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var input = new FileInfo(path);
        if (!input.Exists || input.Length == 0 || input.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
        var sections = new Dictionary<ReportSource, string>();
        if (input.Extension.ToLowerInvariant() is ".zip" or ".rar")
        {
            using var archive = ZipFile.OpenRead(path);
            if (archive.Entries.Count > 8192 || archive.Entries.Any(e => e.FullName.ToLowerInvariant() is "pack.mcmeta" or "level.dat"
                    || e.FullName.StartsWith("shaders/", StringComparison.OrdinalIgnoreCase))) return null;
            var files = archive.Entries.Where(entry => entry.Length > 0 && Path.GetExtension(entry.Name).ToLowerInvariant() is ".log" or ".txt")
                .GroupBy(entry => ClassifyReport(entry.Name))
                .Select(g => (Kind: g.Key, File: g.MaxBy(e => e.LastWriteTime)!))
                .Where(e => e.Kind != ReportSource.Other).ToArray();
            if (!files.Any(e => e.Kind != ReportSource.ModList)) return null;
            foreach (var (kind, file) in files)
            {
                ct.ThrowIfCancellationRequested();
                await using var stream = file.Open();
                sections[kind] = await ReadReportSampleAsync(stream, ct).ConfigureAwait(false);
            }
        }
        else if (input.Extension.ToLowerInvariant() is ".log" or ".txt")
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                16384, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var text = await ReadReportSampleAsync(file, ct).ConfigureAwait(false);
            var kind = ClassifyReport(input.Name);
            if (kind == ReportSource.Other)
            {
                if (text.Contains("Minecraft Crash Report", StringComparison.OrdinalIgnoreCase)) kind = ReportSource.Crash;
                else if (text.Contains("A fatal error has been detected by the Java Runtime", StringComparison.OrdinalIgnoreCase)) kind = ReportSource.Java;
                else if (text.Contains("Minecraft", StringComparison.OrdinalIgnoreCase) || text.Contains("java.lang.", StringComparison.Ordinal)
                         || text.Contains("[Render thread/", StringComparison.Ordinal)) kind = ReportSource.Game;
                else return null;
            }
            sections[kind] = text;
        }
        else return null;
        ct.ThrowIfCancellationRequested();
        if (!sections.Any(s => s.Key != ReportSource.ModList && !string.IsNullOrWhiteSpace(s.Value))) return null;
        var mods = sections.GetValueOrDefault(ReportSource.ModList)?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => s.Length <= 255 && s.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) && Path.GetFileName(s) == s)
            .Take(2048).ToArray();
        var launcher = sections.GetValueOrDefault(ReportSource.Launcher) ?? "";
        var gameStart = launcher.LastIndexOf("以下为游戏输出的最后一段内容", StringComparison.Ordinal);
        if (gameStart >= 0) launcher = launcher[gameStart..];
        return AnalyzeCrashLogs(launcher + "\n" + sections.GetValueOrDefault(ReportSource.Game),
            sections.GetValueOrDefault(ReportSource.Crash), sections.GetValueOrDefault(ReportSource.Java),
            sections.GetValueOrDefault(ReportSource.Debug), mods);
    }

    private static async Task<string> ReadReportSampleAsync(Stream stream, CancellationToken ct)
    {
        // Keep both the loader header and the final exception, even for long game logs.
        const int half = 80 * 1024;
        const int maxInput = 32 * 1024 * 1024;
        var sample = new byte[half * 2];
        var length = await stream.ReadAtLeastAsync(sample, sample.Length, false, ct).ConfigureAwait(false);
        var truncated = false;
        if (length == sample.Length && stream.CanSeek && stream.Length > length)
        {
            stream.Seek(-half, SeekOrigin.End);
            length = half + await stream.ReadAtLeastAsync(sample.AsMemory(half), half, false, ct).ConfigureAwait(false);
            truncated = true;
        }
        else if (length == sample.Length && !stream.CanSeek)
        {
            var tail = new byte[half];
            var total = length;
            int n;
            while ((n = await stream.ReadAtLeastAsync(tail, half, false, ct).ConfigureAwait(false)) > 0)
            {
                if ((total += n) > maxInput) throw new InvalidDataException("日志文件过大。");
                sample.AsSpan(half + n).CopyTo(sample.AsSpan(half));
                tail.AsSpan(0, n).CopyTo(sample.AsSpan(sample.Length - n));
                truncated = true;
            }
        }
        if (truncated)
        {
            var start = Array.LastIndexOf(sample, (byte)'\n', half - 1, half);
            var end = Array.IndexOf(sample, (byte)'\n', half, length - half);
            if (start < 0) start = 0;
            if (end < 0) end = length;
            Array.Fill(sample, (byte)' ', start, end - start);
            sample[start] = (byte)'\n';
        }
        using var buffer = new MemoryStream(sample, 0, length, false);
        using var reader = new StreamReader(buffer, Encoding.UTF8, true);
        var sanitized = new StringBuilder();
        await foreach (var line in LogText.ReadLinesAsync(reader, 4096, ct).ConfigureAwait(false))
        {
            if (line.Contains('\0')) throw new InvalidDataException("日志文件不是可识别的文本。");
            sanitized.AppendLine(line);
        }
        return sanitized.ToString();
    }
}
