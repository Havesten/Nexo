using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Download;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    private enum PackKind { Unknown, Mcbbs, MultiMc, Modrinth, CurseForge, Hmcl, Bundle }

    private static readonly string[] PackManifests = ["mcbbs.packmeta", "mmc-pack.json", "modrinth.index.json",
        "manifest.json", "modpack.json", "modpack.zip", "modpack.mrpack", "instance.cfg"];

    // Check the root first. Files further down (such as a mod's own manifest) are not pack metadata.
    private static PackKind DetectPack(ZipArchive archive, out ZipArchiveEntry? entry)
    {
        entry = null;
        var best = int.MaxValue;
        foreach (var candidate in archive.Entries)
        {
            var path = candidate.FullName.Replace('\\', '/');
            var slash = path.IndexOf('/');
            if (slash == 0 || slash != path.LastIndexOf('/')) continue;
            var name = path[(slash + 1)..];
            var index = Array.FindIndex(PackManifests, n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (index < 0) continue;
            var score = index + (slash >= 0 ? PackManifests.Length : 0);
            if (score >= best) continue;
            entry = candidate;
            best = score;
            if (best == 0) break;
        }
        if (entry is null) return PackKind.Unknown;
        return PackManifests[best % PackManifests.Length] switch
        {
            "mcbbs.packmeta" => PackKind.Mcbbs,
            "mmc-pack.json" or "instance.cfg" => PackKind.MultiMc,
            "modrinth.index.json" => PackKind.Modrinth,
            "manifest.json" => HasJsonProperty(entry, "addons") ? PackKind.Mcbbs : PackKind.CurseForge,
            "modpack.json" => PackKind.Hmcl,
            _ => PackKind.Bundle
        };
    }

    public static bool IsModpackArchive(string file)
    {
        if (file.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase)) return true;
        if (Path.GetExtension(file).ToLowerInvariant() is not (".zip" or ".rar")) return false;
        using var archive = ZipFile.OpenRead(file);
        return DetectPack(archive, out _) != PackKind.Unknown;
    }

    public Task<GameInstance> InstallModpackAsync(string archivePath, string? overrideName = null,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default, string? minecraftRoot = null, ModpackProject? project = null, string? sourceFileId = null)
        => InstallPackAsync(archivePath, overrideName, progress, ct, minecraftRoot, project, null, sourceFileId);

    public Task<GameInstance> InstallMrpackAsync(string mrpackPath, string? overrideName = null,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default, string? minecraftRoot = null, ModpackProject? project = null)
        => InstallPackAsync(mrpackPath, overrideName, progress, ct, minecraftRoot, project, PackKind.Modrinth);

    public Task<GameInstance> InstallCurseForgeAsync(string archivePath, string? overrideName = null,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default, string? minecraftRoot = null, ModpackProject? project = null)
        => InstallPackAsync(archivePath, overrideName, progress, ct, minecraftRoot, project, PackKind.CurseForge);

    public Task<GameInstance> InstallMcbbsAsync(string archivePath, string? overrideName = null,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default, string? minecraftRoot = null, ModpackProject? project = null)
        => InstallPackAsync(archivePath, overrideName, progress, ct, minecraftRoot, project, PackKind.Mcbbs);

    public Task<GameInstance> InstallHmclAsync(string archivePath, string? overrideName = null,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default, string? minecraftRoot = null, ModpackProject? project = null)
        => InstallPackAsync(archivePath, overrideName, progress, ct, minecraftRoot, project, PackKind.Hmcl);

    public Task<GameInstance> InstallMultiMcAsync(string archivePath, string? overrideName = null,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default, string? minecraftRoot = null, ModpackProject? project = null)
        => InstallPackAsync(archivePath, overrideName, progress, ct, minecraftRoot, project, PackKind.MultiMc);

    private static async Task<T> WithPackAsync<T>(string path, string fallback, Func<ZipArchive, PackPlan, Task<T>> consume,
        CancellationToken ct, bool allowBundle = true)
    {
        await InstallTransferScope.WaitAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        using var archive = ZipFile.OpenRead(path);
        ValidatePackEntries(archive, ct);
        var kind = DetectPack(archive, out var entry);
        if (kind == PackKind.Bundle)
        {
            if (!allowBundle) throw new InvalidDataException("内附整合包不能再次嵌套。");
            // Never extract any executables bundled with a pack.
            var folder = Directory.CreateTempSubdirectory("NexoPack-");
            var temporary = Path.Combine(folder.FullName, "modpack.zip");
            try
            {
                await CopyPackEntryAsync(entry!, temporary, ct).ConfigureAwait(false);
                return await WithPackAsync(temporary, fallback, consume, ct, false).ConfigureAwait(false);
            }
            finally
            {
                File.Delete(temporary);
                folder.Delete();
            }
        }
        var plan = await PlanPackAsync(archive, kind, entry, fallback, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return await consume(archive, plan).ConfigureAwait(false);
    }

    private Task<GameInstance> InstallPackAsync(string path, string? name, IProgress<OperationProgress>? progress,
        CancellationToken ct, string? root, ModpackProject? project, PackKind? expected, string? sourceFileId = null)
    {
        progress?.Report(new("解析整合包", 5, 100, "正在读取清单…"));
        return WithPackAsync(path, Path.GetFileNameWithoutExtension(path), async (archive, plan) =>
        {
            if (expected.HasValue && expected != plan.Kind && !(expected == PackKind.CurseForge && plan.Kind == PackKind.Mcbbs))
                throw new InvalidDataException("整合包格式与清单不符。");
            using var workspace = await BeginImportAsync(root, string.IsNullOrWhiteSpace(name) ? plan.Name : name.Trim(),
                plan.Game, plan.Loaders, ct).ConfigureAwait(false);
            var inst = workspace.Instance;
            InstallEstimate.Require(inst.Directory, plan.Overrides.Values.Sum(e => e.Length) + plan.Downloads.Sum(f => f.Size ?? 0));
            progress?.Report(new("解压配置", 15, 100, "正在提取整合包文件…"));
            foreach (var (relative, entry) in plan.Overrides)
                await CopyPackEntryAsync(entry, Path.Combine(inst.Directory, relative), ct).ConfigureAwait(false);
            if (plan.Downloads.Count > 0)
                await DownloadModrinthFilesAsync(plan.Downloads, inst.Directory, progress, ct).ConfigureAwait(false);
            if (plan.Curse.Count > 0)
                await DownloadCurseForgeFilesAsync(plan.Curse, inst.Directory, progress, ct).ConfigureAwait(false);
            MmcPatches? updates = null;
            if (plan.Mmc is not null)
            {
                updates = ReadMmcPatches(archive, plan.Prefix, plan.Components, ct);
                plan.Setup = await MigrateMmcSettingsAsync(plan.Mmc, archive, plan.Prefix, inst.Directory, ct).ConfigureAwait(false);
            }
            if (plan.Kind is PackKind.CurseForge or PackKind.Modrinth)
                await RecordPackAsync(inst.Directory, plan, path, sourceFileId, ct).ConfigureAwait(false);
            inst = await FinishImportAsync(workspace, progress, ct, plan.Version, plan.Setup, updates, project).ConfigureAwait(false);
            progress?.Report(new("整合包安装完成", 100, 100, $"整合包「{inst.Name}」已就绪"));
            return inst;
        }, ct);
    }

    // Keep only the configured workers live. A large manifest should not queue one Task, wait
    // handle and dispatcher notification per file. The current transfer scope flows into each worker.
    private async Task ForEachPackFileAsync<T>(IReadOnlyList<T> files, Func<T, CancellationToken, ValueTask> fetch,
        IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        if (files.Count == 0) return;
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = await GetConfiguredDownloadConcurrencyAsync(ct).ConfigureAwait(false),
            CancellationToken = ct
        };
        using var batch = InstallTransferScope.TrackFiles(files.Count);
        var done = 0;
        var gate = new object();
        var next = Environment.TickCount64;
        await Parallel.ForEachAsync(files, options, async (file, token) =>
        {
            await InstallTransferScope.WaitAsync(token).ConfigureAwait(false);
            await fetch(file, token).ConfigureAwait(false);
            batch?.Completed();
            if (progress == null) return;
            lock (gate)
            {
                var count = ++done;
                var now = Environment.TickCount64;
                if (count < files.Count && now < next) return;
                next = now + 90;
                progress.Report(new("下载整合包文件", 20 + 57L * count / files.Count, 100,
                    $"正在下载整合包文件 ({count}/{files.Count})…"));
            }
        }).ConfigureAwait(false);
    }

    private async Task DownloadModrinthFilesAsync(List<PackDownload> downloadFiles, string instanceDir,
        IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        if (downloadFiles.Count == 0) return;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(instanceDir));
        var failedFiles = new ConcurrentBag<string>();
        await ForEachPackFileAsync(downloadFiles, async (file, token) =>
        {
            var dest = Path.GetFullPath(Path.Combine(root, PackPath(file.RelPath)));
            if (!dest.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("整合包文件路径超出实例目录。");
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            if (!await DownloadFileWithVerificationAsync(file.Urls, dest, file.Sha1, file.Size, token,
                    maxBytes: MaxPackFile).ConfigureAwait(false))
                failedFiles.Add(file.RelPath);
        }, progress, ct).ConfigureAwait(false);
        if (!failedFiles.IsEmpty)
            throw new IOException($"整合包有 {failedFiles.Count} 个文件下载或校验失败（例如：{failedFiles.First()}）。");
    }

    private static JsonDocument ReadManifest(ZipArchiveEntry entry)
    {
        if (entry.Length > 32 * 1024 * 1024) throw new InvalidDataException($"整合包清单 {entry.Name} 过大。");
        using var stream = entry.Open();
        try
        {
            return JsonDocument.Parse(stream, new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"整合包清单 {entry.Name} 格式有误，请检查文件是否完整。", ex);
        }
    }

    private static string PackPath(string relative)
    {
        var normalized = relative.Replace('\\', '/');
        if (Path.IsPathRooted(normalized) || normalized.Length == 0)
            throw new InvalidDataException("整合包文件路径无效。");
        foreach (var segment in normalized.Split('/'))
        {
            if (segment is "" or "." or ".." || segment.Contains(':'))
                throw new InvalidDataException($"整合包文件路径无效：{relative}");
            VersionProfile.RequireName(segment);
        }
        return normalized;
    }

    private static async Task CopyPackEntryAsync(ZipArchiveEntry entry, string target, CancellationToken ct)
    {
        await InstallTransferScope.WaitAsync(ct).ConfigureAwait(false);
        if ((entry.ExternalAttributes >> 16 & 0xf000) == 0xa000)
            throw new InvalidDataException($"整合包中含有符号链接：{entry.Name}");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await using var source = entry.Open();
        await using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true);
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            int n;
            while ((n = await source.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
            {
                await InstallTransferScope.WaitAsync(ct).ConfigureAwait(false);
                if (output.Position + n > entry.Length) throw new InvalidDataException("整合包文件大小异常。");
                await output.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            }
            if (output.Position != entry.Length) throw new InvalidDataException($"整合包内的 {entry.Name} 不完整。");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

}
