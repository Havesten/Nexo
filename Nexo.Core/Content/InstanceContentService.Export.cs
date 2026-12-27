using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    private sealed record ExportSource(string File, string Path, long Size, DateTime ModifiedAt)
    {
        public void CheckUnchanged()
        {
            var info = new FileInfo(File);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint)
                || info.Length != Size || info.LastWriteTimeUtc != ModifiedAt)
                throw new IOException($"导出时文件被更改，请稍后重试：{Path}");
        }
    }

    public static string? BundledLauncherPath()
    {
        var path = Environment.ProcessPath;
        if (path is null || !Path.GetFileName(path).Equals("Nexo.exe", StringComparison.OrdinalIgnoreCase)
            || File.Exists(Path.ChangeExtension(path, ".dll"))) return null;
        return path;
    }

    public async Task<string> ExportModpackAsync(ModpackExportRequest request,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OutputPath);
        var inst = await RequireInstanceAsync(request.InstanceId, ct).ConfigureAwait(false);
        var settings = await _settings.GetAsync(ct).ConfigureAwait(false);
        request = request with
        {
            PackName = string.IsNullOrWhiteSpace(request.PackName) ? inst.Name : request.PackName.Trim(),
            PackVersion = string.IsNullOrWhiteSpace(request.PackVersion) ? "1.0.0" : request.PackVersion.Trim()
        };
        if (!Enum.IsDefined(request.Format)) throw new InvalidDataException("导出格式无效。");
        if (request.ModrinthUploadMode && (request.DontCheckHostedAssets || request.IncludeLauncher ||
            request.Format != ModpackExportFormat.ModrinthMrpack))
            throw new InvalidDataException("上传模式需要使用 Modrinth 格式并联网识别托管资源，且不能附带启动器。");
        if (request.IncludeLauncher && request.Format == ModpackExportFormat.StandardArchive)
            throw new InvalidDataException("标准文件归档没有安装清单，不能附带启动器。");
        var output = Path.GetFullPath(request.OutputPath);
        var directory = Path.GetDirectoryName(output)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".nexo-export-{Guid.NewGuid():N}.tmp");
        var pack = request.IncludeLauncher ? temp + ".pack" : temp;
        var original = new FileInfo(output);
        var previous = original.Exists ? (original.Length, original.LastWriteTimeUtc) : ((long, DateTime)?)null;
        if (original.Exists && original.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("无法将导出文件写入符号链接。");
        var launcher = request.IncludeLauncher ? BundledLauncherPath()
            ?? throw new InvalidOperationException("附带启动器需要使用已发布的 Nexo.exe。") : null;
        try
        {
            progress?.Report(new("选择导出文件", 1, 100, "正在检查整合包文件…"));
            await Task.Run(async () =>
            {
                var rules = new ModpackExportRules.Matcher(request.Rules ?? ModpackExportRules.DefaultRules(request));
                var gathered = CollectExportSources(inst, request, rules, output, ct);
                var hosted = await ResolveHostedAssetsAsync(gathered.Normal, request, progress, ct)
                    .ConfigureAwait(false);
                var prefix = request.Format == ModpackExportFormat.StandardArchive ? "" : "overrides/";
                var payload = gathered.Normal.Where(f => !hosted.ContainsKey(f.Path))
                    .Select(f => f with { Path = prefix + f.Path }).ToList();
                if (launcher is null) payload.AddRange(gathered.Extra);
                progress?.Report(new("打包整合包", 42, 100, $"正在写入 {payload.Count} 个文件…"));
                var manifest = BuildExportManifest(inst, request, hosted);
                await WriteArchiveAsync(pack, payload, manifest, progress, 42, launcher is null ? 97 : 89, ct).ConfigureAwait(false);
                if (launcher is not null)
                {
                    var outer = new List<ExportSource>
                    {
                        Source(new FileInfo(launcher), "Nexo.exe"),
                        Source(new FileInfo(pack), request.Format == ModpackExportFormat.ModrinthMrpack ? "modpack.mrpack" : "modpack.zip")
                    };
                    outer.AddRange(gathered.Extra);
                    if (request.IncludeLauncherCustom && settings.Appearance.CustomBackgroundPath is { Length: > 0 } background
                        && File.Exists(background) && Path.GetExtension(background).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp")
                        outer.Add(Source(new FileInfo(background), "Nexo/Pictures/" + Path.GetFileName(background)));
                    await WriteArchiveAsync(temp, outer, null, progress, 89, 97, ct).ConfigureAwait(false);
                }
                foreach (var file in gathered.Normal) file.CheckUnchanged();
                foreach (var file in gathered.Extra) file.CheckUnchanged();
            }, ct).ConfigureAwait(false);

            progress?.Report(new("校验整合包", 99, 100, "正在确认导出文件…"));
            ct.ThrowIfCancellationRequested();
            if (previous is { } snapshot)
            {
                original.Refresh();
                if (!original.Exists || original.Attributes.HasFlag(FileAttributes.ReparsePoint)
                    || (original.Length, original.LastWriteTimeUtc) != snapshot)
                    throw new IOException("导出期间目标文件发生变化，已保留原文件。");
                File.Replace(temp, output, null);
            }
            else File.Move(temp, output);
            progress?.Report(new("导出完成", 100, 100, $"已导出至 {output}"));
            return output;
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { }
            if (pack != temp) try { File.Delete(pack); } catch (IOException) { }
        }
    }

    private static ExportSource Source(FileInfo file, string relative)
    {
        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || ModpackExportRules.IsPrivateFile(file.Name))
            throw new InvalidDataException($"无法追加此文件：{file.Name}");
        return new(file.FullName, PackPath(relative), file.Length, file.LastWriteTimeUtc);
    }

    private static (List<ExportSource> Normal, List<ExportSource> Extra) CollectExportSources(GameInstance instance,
        ModpackExportRequest request, ModpackExportRules.Matcher rules, string output, CancellationToken ct)
    {
        var normal = new List<ExportSource>();
        var extra = new List<ExportSource>();
        var root = new DirectoryInfo(instance.GameDirectory);
        var versionName = Path.GetFileName(instance.Directory);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Walk(root, "", normal, true);
        if (!request.AdditionalFiles.IsDefaultOrEmpty)
        {
            foreach (var path in request.AdditionalFiles)
            {
                ct.ThrowIfCancellationRequested();
                if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
                    throw new InvalidDataException("追加内容需要指定本地文件或文件夹的完整路径。");
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                if (!seen.Add(full)) continue;
                if (Directory.Exists(full))
                {
                    var folder = new DirectoryInfo(full);
                    if (folder.Parent is null || ModpackExportRules.SkipFolder(folder.Name, true))
                        throw new InvalidDataException($"不支持追加该文件夹：{folder.Name}");
                    Walk(folder, folder.Name + "/", extra, false);
                }
                else if (!File.Exists(full)) throw new FileNotFoundException($"未找到要追加的文件：{full}", full);
                else if (!full.Equals(output, StringComparison.OrdinalIgnoreCase)) extra.Add(Source(new(full), Path.GetFileName(full)));
            }
        }
        normal.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path));
        return (normal, extra);

        void Walk(DirectoryInfo folder, string prefix, List<ExportSource> files, bool filter)
        {
            ct.ThrowIfCancellationRequested();
            if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"无法导出链接目录：{folder.Name}");
            foreach (var entry in folder.EnumerateFileSystemInfos("*", ModpackExportRules.SafeEnumeration))
            {
                ct.ThrowIfCancellationRequested();
                if (entry.Name.StartsWith(".nexo-", StringComparison.OrdinalIgnoreCase)) continue;
                var relative = prefix + entry.Name;
                if (entry is DirectoryInfo sub)
                {
                    if (ModpackExportRules.SkipFolder(entry.Name, prefix.Length == 0)) continue;
                    if (filter && prefix.Length == 0 && !rules.MayContain(entry.Name)) continue;
                    Walk(sub, relative + "/", files, filter);
                    continue;
                }
                if (entry is not FileInfo file || ModpackExportRules.IsPrivateFile(file.Name)
                    || file.FullName.Equals(output, StringComparison.OrdinalIgnoreCase) || filter && !rules.Matches(relative)) continue;
                if (prefix.Length == 0 && (file.Name.Equals(versionName + ".jar", StringComparison.OrdinalIgnoreCase)
                    || file.Name.Equals(versionName + ".json", StringComparison.OrdinalIgnoreCase))) continue;
                files.Add(Source(file, relative));
            }
        }
    }

    private static (string Name, byte[] Data)? BuildExportManifest(GameInstance inst, ModpackExportRequest request,
        Dictionary<string, HostedFile> hosted)
    {
        if (request.Format == ModpackExportFormat.StandardArchive) return null;
        var loaders = inst.Loaders.Where(l => l.Type is LoaderType.Fabric or LoaderType.NeoForge or
            LoaderType.Forge or LoaderType.Quilt or LoaderType.Cleanroom or LoaderType.LiteLoader or LoaderType.LegacyFabric)
            .DistinctBy(l => l.Type).ToArray();
        var files = hosted.Values.OrderBy(f => f.Source.Path, StringComparer.OrdinalIgnoreCase);
        if (request.Format == ModpackExportFormat.ModrinthMrpack)
        {
            var dependencies = new Dictionary<string, string> { ["minecraft"] = inst.GameVersion };
            foreach (var loader in loaders)
                dependencies[loader.Type switch
                {
                    LoaderType.Fabric => "fabric-loader", LoaderType.Quilt => "quilt-loader",
                    LoaderType.LegacyFabric => "legacy-fabric-loader", _ => loader.Type.ToString().ToLowerInvariant()
                }] = loader.Version;
            return ("modrinth.index.json", JsonSerializer.SerializeToUtf8Bytes(new
            {
                formatVersion = 1, game = "minecraft", versionId = request.PackVersion,
                name = request.PackName, summary = inst.SummaryNote ?? "", dependencies,
                files = files.Select(f => new
                {
                    path = f.Source.Path, hashes = new { sha1 = f.Sha1, sha512 = f.Sha512 },
                    downloads = f.Urls, fileSize = f.Source.Size
                })
            }));
        }
        return ("manifest.json", JsonSerializer.SerializeToUtf8Bytes(new
        {
            minecraft = new
            {
                version = inst.GameVersion,
                modLoaders = loaders.Select((l, index) => new { id = $"{l.Type.ToString().ToLowerInvariant()}-{l.Version}", primary = index == 0 })
            },
            manifestType = "minecraftModpack", manifestVersion = 1,
            name = request.PackName, version = request.PackVersion, overrides = "overrides",
            files = files.Select(f => new { projectID = f.ProjectId, fileID = f.FileId, required = true,
                folder = f.Source.Path[..f.Source.Path.LastIndexOf('/')] })
        }));
    }

    private static async Task WriteArchiveAsync(string output, List<ExportSource> payload,
        (string Name, byte[] Data)? manifest, IProgress<OperationProgress>? progress, int start, int end, CancellationToken ct)
    {
        var expected = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var total = payload.Sum(f => f.Size);
        var timer = Stopwatch.StartNew();
        long written = 0;
        await using (var stream = new FileStream(output, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, true))
        await using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            if (manifest is { } meta)
            {
                expected.Add(meta.Name, meta.Data.Length);
                await using var target = zip.CreateEntry(meta.Name).Open();
                await target.WriteAsync(meta.Data, ct).ConfigureAwait(false);
            }
            var buffer = new byte[131072];
            foreach (var file in payload)
            {
                ct.ThrowIfCancellationRequested();
                if (!expected.TryAdd(file.Path, file.Size)) throw new InvalidDataException($"导出内容存在同名文件：{file.Path}");
                file.CheckUnchanged();
                var level = Path.GetExtension(file.Path).ToLowerInvariant() is ".jar" or ".zip" or ".rar" or ".png" or ".jpg" or ".mrpack" or ".mp4"
                    ? CompressionLevel.NoCompression : CompressionLevel.Optimal;
                var entry = zip.CreateEntry(file.Path, level);
                if (file.ModifiedAt.Year is > 1980 and < 2107) entry.LastWriteTime = file.ModifiedAt.ToLocalTime();
                await using var input = new FileStream(file.File, FileMode.Open, FileAccess.Read, FileShare.Read,
                    81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await using var target = entry.Open();
                int n;
                while ((n = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    written += n;
                    if (timer.ElapsedMilliseconds < 100) continue;
                    timer.Restart();
                    progress?.Report(new("打包整合包", start + (end - start) * written / Math.Max(1, total), 100, $"正在写入 {file.Path}"));
                }
            }
        }

        ct.ThrowIfCancellationRequested();
        using var check = ZipFile.OpenRead(output);
        if (check.Entries.Count != expected.Count) throw new IOException("导出文件数量校验失败。");
        foreach (var entry in check.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (!expected.Remove(entry.FullName, out var length) || entry.Length != length)
                throw new IOException($"导出文件校验失败：{entry.FullName}");
        }
        if (manifest is { } metadata)
        {
            await using var content = check.GetEntry(metadata.Name)!.Open();
            var bytes = new byte[metadata.Data.Length];
            await content.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            if (!bytes.AsSpan().SequenceEqual(metadata.Data)) throw new IOException("整合包清单校验失败。");
        }
    }
}
