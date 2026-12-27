using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using Nexo.Core.Storage;

namespace Nexo.Core.Diagnostics;

public sealed partial class DiagnosticsService
{
    private const int MiB = 1024 * 1024;

    public Task<string> ExportLauncherLogsAsync(string outputZipPath, bool includeHistory, CancellationToken ct = default) =>
        WriteArchiveAsync(outputZipPath, async archive =>
        {
            var files = EnumerateLogs(ct).Where(x => includeHistory || x.IsCurrent).ToArray();
            if (files.Length == 0) throw new IOException("没有可导出的启动器日志。");
            foreach (var file in files)
                await AddTextFileAsync(archive, file.Path, file.Name, long.MaxValue, ct).ConfigureAwait(false);
        }, ct);

    public Task<string> ExportDiagnosticBundleAsync(string outputZipPath, CancellationToken ct = default) =>
        ExportDiagnosticBundleAsync(outputZipPath, null, null, null, ct);

    public Task<string> ExportDiagnosticBundleAsync(string outputZipPath, string? instanceDirectory,
        string? instanceSummary, string? crashSummaryText, CancellationToken ct = default) =>
        WriteArchiveAsync(outputZipPath, async archive =>
        {
            foreach (var file in EnumerateLogs(ct).Take(10))
                await AddTextFileAsync(archive, file.Path, "nexo-logs/" + file.Name, 4 * MiB, ct).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(instanceDirectory) && Directory.Exists(instanceDirectory))
            {
                var root = Path.GetFullPath(instanceDirectory);
                foreach (var name in new[] { "latest.log", "debug.log" })
                    await AddGameLogAsync(Path.Combine(root, "logs", name), "game-logs/" + name, 8 * MiB).ConfigureAwait(false);
                foreach (var report in Files("crash-reports", "*.txt").Take(3))
                    await AddGameLogAsync(report.FullName, "crash-reports/" + report.Name, 4 * MiB).ConfigureAwait(false);
                foreach (var jvm in Files("", "hs_err_pid*.log").Take(2))
                    await AddGameLogAsync(jvm.FullName, "jvm-crash/" + jvm.Name, 4 * MiB).ConfigureAwait(false);

                var mods = Files("mods", "*").Where(f => f.Extension.Equals(".jar", StringComparison.OrdinalIgnoreCase)
                    || f.Extension.Equals(".disabled", StringComparison.OrdinalIgnoreCase))
                    .Select(x => x.Name).Order(StringComparer.OrdinalIgnoreCase).ToArray();
                if (mods.Length > 0)
                {
                    using var writer = CreateWriter(archive, "mods-list.txt");
                    writer.WriteLine($"Total Mods: {mods.Length}");
                    foreach (var mod in mods)
                    {
                        ct.ThrowIfCancellationRequested();
                        writer.WriteLine(LogText.Sanitize(mod));
                    }
                }

                IEnumerable<FileInfo> Files(string folder, string pattern)
                {
                    var path = new DirectoryInfo(Path.Combine(root, folder));
                    if (!LauncherCleanup.SafePath(path, root)) return [];
                    return path.EnumerateFiles(pattern, new EnumerationOptions
                        { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true })
                        .OrderByDescending(f => f.LastWriteTimeUtc);
                }

                async Task AddGameLogAsync(string path, string name, int limit)
                {
                    var file = new FileInfo(path);
                    if (file.Exists && !file.Attributes.HasFlag(FileAttributes.ReparsePoint)
                        && LauncherCleanup.SafePath(file.Directory, root))
                        await AddTextFileAsync(archive, file.FullName, name, limit, ct).ConfigureAwait(false);
                }
            }

            if (!string.IsNullOrWhiteSpace(crashSummaryText))
            {
                using var writer = CreateWriter(archive, "crash-analysis.txt");
                writer.Write(LogText.Sanitize(crashSummaryText));
            }
            using var summary = CreateWriter(archive, "environment.txt");
            summary.WriteLine($"Nexo Version: {typeof(DiagnosticsService).Assembly.GetName().Version?.ToString(3)}");
            summary.WriteLine($"OS: {Environment.OSVersion}");
            summary.WriteLine($"Runtime: {RuntimeInformation.FrameworkDescription}");
            summary.WriteLine($"Arch: {RuntimeInformation.ProcessArchitecture}");
            summary.WriteLine($"CPU Count: {Environment.ProcessorCount}");
            summary.WriteLine($"GeneratedAt: {DateTimeOffset.Now:O}");
            if (!string.IsNullOrWhiteSpace(instanceSummary)) summary.WriteLine($"Instance: {LogText.Sanitize(instanceSummary)}");
            if (!string.IsNullOrWhiteSpace(instanceDirectory)) summary.WriteLine($"InstanceDir: {LogText.Sanitize(instanceDirectory)}");
        }, ct);

    private async Task<string> WriteArchiveAsync(string target, Func<ZipArchive, Task> build, CancellationToken ct)
    {
        if (!Path.GetExtension(target).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请将日志保存为 ZIP 文件。", nameof(target));
        var output = Path.GetFullPath(target);
        await FlushAsync(ct).ConfigureAwait(false);
        return await Task.Run(async () =>
        {
            var parent = Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            var temp = Path.Combine(parent.FullName, $".nexo-{Guid.NewGuid():N}.tmp");
            try
            {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
                    await build(archive).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                File.Move(temp, output, overwrite: true);
                Record("INFO", "Diagnostics", "已导出 " + Path.GetFileName(output));
                return output;
            }
            finally
            {
                try { File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }, ct).ConfigureAwait(false);
    }

    private static StreamWriter CreateWriter(ZipArchive zip, string name) =>
        new(zip.CreateEntry(name, CompressionLevel.Fastest).Open(), Encoding.UTF8, 16384);

    // Keep an active game's output bounded to its size when opened, even when it is continuously growing.
    private sealed class LogSnapshot : FileStream
    {
        private long _remaining;
        public long Skipped { get; }

        public LogSnapshot(string path, long limit)
            : base(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 16384,
                FileOptions.Asynchronous | FileOptions.SequentialScan)
        {
            var size = Length;
            _remaining = Math.Min(size, limit);
            Skipped = size - _remaining;
            if (Skipped > 0) Position = Skipped;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_remaining == 0) return 0;
            var count = await base.ReadAsync(buffer[..(int)Math.Min(_remaining, buffer.Length)], ct).ConfigureAwait(false);
            _remaining -= count;
            return count;
        }
    }

    private static async Task AddTextFileAsync(ZipArchive archive, string file, string name, long limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var source = new LogSnapshot(file, limit);
        using var reader = new StreamReader(source, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 16384);
        using var writer = CreateWriter(archive, name);
        var skipFirst = source.Skipped > 0;
        if (skipFirst) writer.WriteLine($"[Nexo] 仅保留最后 {limit / MiB} MB 内的完整日志行。");
        await foreach (var line in LogText.ReadLinesAsync(reader, 128 * 1024, ct).ConfigureAwait(false))
        {
            if (skipFirst) { skipFirst = false; continue; }
            writer.WriteLine(line);
        }
    }
}
