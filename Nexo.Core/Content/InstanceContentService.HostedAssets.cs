using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Content;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    private sealed record HostedFile(ExportSource Source, string Sha1, string Sha512, uint Fingerprint,
        string[] Urls, int ProjectId = 0, int FileId = 0);

    private static bool IsHostedCandidate(ExportSource source)
    {
        if (source.Size == 0 || !source.Path.Contains('/')) return false;
        var top = source.Path[..source.Path.IndexOf('/')];
        return Path.GetExtension(source.Path).ToLowerInvariant() is ".jar" or ".zip" or ".rar" or ".disabled" or ".old"
            && (top.Contains("mods", StringComparison.OrdinalIgnoreCase) || top.Contains("packs", StringComparison.OrdinalIgnoreCase)
            || top.Equals("openloader", StringComparison.OrdinalIgnoreCase) || top.Equals("resources", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<Dictionary<string, HostedFile>> ResolveHostedAssetsAsync(List<ExportSource> sources,
        ModpackExportRequest request, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        var output = new Dictionary<string, HostedFile>(StringComparer.OrdinalIgnoreCase);
        if (request.Format == ModpackExportFormat.StandardArchive || request.DontCheckHostedAssets) return output;
        var candidates = sources.Where(IsHostedCandidate).ToArray();
        if (candidates.Length == 0) return output;
        var modrinth = request.Format == ModpackExportFormat.ModrinthMrpack;
        var cf = !request.ModrinthUploadMode;
        var hashed = new HostedFile[candidates.Length];
        int completed = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, hashed.Length), new ParallelOptions
        {
            CancellationToken = ct, MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 3)
        }, async (i, token) =>
        {
            hashed[i] = await HashAssetAsync(candidates[i], cf, modrinth, token).ConfigureAwait(false);
            var done = Interlocked.Increment(ref completed);
            if (done == 1 || done == hashed.Length || done % Math.Max(1, hashed.Length / 40) == 0)
                progress?.Report(new("识别托管资源", 2 + 30L * done / hashed.Length, 100, $"正在识别资源（{done}/{hashed.Length}）"));
        }).ConfigureAwait(false);
        const string cfRoot = "https://mod.mcimirror.top";
        foreach (var batch in hashed.Chunk(300))
        {
            ct.ThrowIfCancellationRequested();
            var bySha = batch.ToLookup(h => h.Sha1, StringComparer.OrdinalIgnoreCase);
            var byFingerprint = batch.ToLookup(h => h.Fingerprint);
            var mrTask = modrinth ? QueryHostedAsync("https://api.modrinth.com/v2/version_files",
                new { hashes = bySha.Select(g => g.Key), algorithm = "sha1" }, ct) : Task.FromResult<JsonDocument?>(null);
            var cfTask = cf ? QueryHostedAsync(cfRoot + "/curseforge/v1/fingerprints/432",
                new { fingerprints = byFingerprint.Select(g => g.Key) }, ct) : Task.FromResult<JsonDocument?>(null);
            await Task.WhenAll(mrTask, cfTask).ConfigureAwait(false);
            using var mr = await mrTask.ConfigureAwait(false);
            using var curse = await cfTask.ConfigureAwait(false);
            if (mr?.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var row in mr.RootElement.EnumerateObject())
                {
                    if (row.Value.ValueKind != JsonValueKind.Object || !row.Value.TryGetProperty("files", out var files)
                        || files.ValueKind != JsonValueKind.Array) continue;
                    foreach (var file in files.EnumerateArray())
                    {
                        if (file.ValueKind != JsonValueKind.Object || !file.TryGetProperty("hashes", out var hashes)
                            || hashes.ValueKind != JsonValueKind.Object || PackText(hashes, "sha1") is not { } hash
                            || !string.Equals(hash, row.Name, StringComparison.OrdinalIgnoreCase)
                            || PackText(file, "url") is not { } url || !ValidUrl(url)) continue;
                        var sha512 = PackText(hashes, "sha512");
                        foreach (var match in bySha[hash])
                        {
                            if (sha512 != null && !sha512.Equals(match.Sha512, StringComparison.OrdinalIgnoreCase)) continue;
                            Add(match, url, 0, 0);
                        }
                    }
                }
            }
            if (curse?.RootElement.ValueKind == JsonValueKind.Object && curse.RootElement.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Object && data.TryGetProperty("exactMatches", out var exact)
                && exact.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in exact.EnumerateArray())
                {
                    if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("file", out var file)
                        || file.ValueKind != JsonValueKind.Object || !uint.TryParse(PackText(file, "fileFingerprint"), out var fp)
                        || !int.TryParse(PackText(file, "id"), out var fileId) || fileId <= 0
                        || !int.TryParse(PackText(file, "modId") ?? PackText(row, "id"), out var projectId) || projectId <= 0) continue;
                    var url = PackText(file, "downloadUrl");
                    if (modrinth && !ValidUrl(url)) continue;
                    var name = PackText(file, "fileName");
                    var hasSize = long.TryParse(PackText(file, "fileLength"), out var size);
                    string? sha1 = null;
                    if (file.TryGetProperty("hashes", out var hashes) && hashes.ValueKind == JsonValueKind.Array)
                        foreach (var h in hashes.EnumerateArray())
                            if (h.ValueKind == JsonValueKind.Object && PackText(h, "algo") == "1") sha1 = PackText(h, "value");
                    foreach (var match in byFingerprint[fp])
                    {
                        if (hasSize && size != match.Source.Size ||
                            sha1 is not null && !sha1.Equals(match.Sha1, StringComparison.OrdinalIgnoreCase)) continue;
                        var sameName = string.Equals(name, Path.GetFileName(match.Source.Path), StringComparison.OrdinalIgnoreCase);
                        if (!modrinth && !sameName || sha1 is null && !(sameName && hasSize)) continue;
                        Add(match, url, projectId, fileId);
                    }
                }
            }
            progress?.Report(new("识别托管资源", 40, 100, $"已识别 {output.Count} 个资源，其余文件随包保存"));
        }
        return output;

        static bool ValidUrl(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0;
        void Add(HostedFile match, string? url, int project, int id)
        {
            var previous = output.GetValueOrDefault(match.Source.Path, match);
            var urls = previous.Urls;
            if (url is not null && !urls.Contains(url, StringComparer.Ordinal)) urls = [.. urls, url];
            output[match.Source.Path] = previous with { Urls = urls, ProjectId = project, FileId = id };
        }
    }

    private async Task<JsonDocument?> QueryHostedAsync(string url, object payload, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(payload) };
            request.Headers.UserAgent.ParseAdd(LauncherRelease.UserAgent);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            await response.Content.LoadIntoBufferAsync(16 * 1024 * 1024, deadline.Token).ConfigureAwait(false);
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(stream, cancellationToken: deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or JsonException)
        {
            // Lookup is optional. Keep the unrecognized resource in overrides when the service is unavailable.
            return null;
        }
    }

    private static async Task<HostedFile> HashAssetAsync(ExportSource source, bool curse, bool modrinth, CancellationToken ct)
    {
        source.CheckUnchanged();
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        using var sha512 = modrinth ? IncrementalHash.CreateHash(HashAlgorithmName.SHA512) : null;
        await using var input = new FileStream(source.File, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(131072);
        try
        {
            uint count = 0;
            int n;
            while ((n = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                sha1.AppendData(buffer, 0, n);
                sha512?.AppendData(buffer, 0, n);
                if (curse) count += Fingerprint.Size(buffer.AsSpan(0, n));
            }
            var hash = new Fingerprint(count);
            if (curse)
            {
                input.Position = 0;
                while ((n = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    hash.Append(buffer.AsSpan(0, n));
            }
            return new(source, Convert.ToHexStringLower(sha1.GetHashAndReset()),
                sha512 is null ? "" : Convert.ToHexStringLower(sha512.GetHashAndReset()), curse ? hash.Value : 0, []);
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    private struct Fingerprint(uint length)
    {
        private const uint M = 0x5bd1e995u;
        private uint _hash = 1u ^ length;
        private uint _chunk;
        private int _shift;

        internal static uint Size(ReadOnlySpan<byte> data)
        {
            uint size = 0;
            foreach (var b in data) if (b is not (9 or 10 or 13 or 32)) size++;
            return size;
        }

        internal void Append(ReadOnlySpan<byte> data)
        {
            foreach (var b in data)
            {
                if (b is 9 or 10 or 13 or 32) continue;
                _chunk |= (uint)b << _shift;
                _shift += 8;
                if (_shift != 32) continue;
                var k = _chunk * M;
                _hash = _hash * M ^ (k ^ k >> 24) * M;
                _chunk = 0;
                _shift = 0;
            }
        }

        internal readonly uint Value
        {
            get
            {
                var h = _shift > 0 ? (_hash ^ _chunk) * M : _hash;
                h = (h ^ h >> 13) * M;
                return h ^ h >> 15;
            }
        }
    }
}
