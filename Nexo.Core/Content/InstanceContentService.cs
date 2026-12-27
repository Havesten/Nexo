using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CmlLib.Core;
using fNbt;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Java;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Java;
using Nexo.Core.Download;
using Nexo.Core.Minecraft;
using Nexo.Core.Storage;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService : IInstanceContentService
{
    private sealed record LiteLoaderMetadata(
        string Version,
        string FileName,
        string TweakClass,
        ImmutableArray<(string Name, string? Url)> Libraries,
        string? ReleaseDate = null);

    private readonly IInstanceService _instances;
    private readonly IGlobalSettingsService _settings;
    private readonly IVersionSetupService _versionSettings;
    private readonly HttpClient _http;
    private readonly MinecraftLauncherFactory _launcherFactory;
    private readonly IJavaManagerService? _java;
    private readonly JavaInstallerPrompt? _confirmInstallerJava;
    private readonly SemaphoreSlim _installerJavaGate = new(1, 1);
    private readonly Func<GameInstance, IReadOnlyCollection<LoaderInfo>, IProgress<OperationProgress>?, CancellationToken, Task>? _prepareImportedRuntime;
    private readonly SemaphoreSlim _saveWriteLock = new(1, 1);
    private readonly ConcurrentDictionary<string, (DateTimeOffset CachedAt, ImmutableArray<LoaderVersionOption> Items)> _loaderVersionsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (DateTimeOffset CachedAt, ImmutableArray<LoaderVersionOption> Items)> _companionModsCache = new(StringComparer.OrdinalIgnoreCase);
    private (DateTimeOffset CachedAt, string RawJson)? _optifineCatalogCache;
    private (DateTimeOffset CachedAt, int Mode, string RawJson)? _liteLoaderCatalogCache;
    private (DateTimeOffset CachedAt, Dictionary<string, string> Promos)? _forgePromosCache;

    public InstanceContentService(IInstanceService instances, IGlobalSettingsService settings, [Microsoft.Extensions.DependencyInjection.FromKeyedServices("resources")] HttpClient http,
        MinecraftLauncherFactory? launcherFactory = null, IJavaManagerService? java = null,
        Func<GameInstance, IReadOnlyCollection<LoaderInfo>, IProgress<OperationProgress>?, CancellationToken, Task>? prepareImportedRuntime = null,
        JavaInstallerPrompt? confirmInstallerJava = null, GlobalBandwidthLimiter? contentLimiter = null,
        IVersionSetupService? versionSettings = null)
    {
        _instances = instances;
        _settings = settings;
        _versionSettings = versionSettings ?? new VersionSetupService();
        _http = http;
        _launcherFactory = launcherFactory ?? new MinecraftLauncherFactory();
        _java = java;
        _prepareImportedRuntime = prepareImportedRuntime;
        _confirmInstallerJava = confirmInstallerJava;
        _contentLimiter = contentLimiter ?? new GlobalBandwidthLimiter();
    }

    public async Task SetAllModsEnabledAsync(Guid instanceId, bool enabled, CancellationToken ct = default)
    {
        var mods = await GetModsAsync(instanceId, ct).ConfigureAwait(false);
        foreach (var m in mods)
        {
            if (m.IsEnabled != enabled)
                await SetModEnabledAsync(instanceId, m.FilePath, enabled, ct).ConfigureAwait(false);
        }
    }

    public async Task<ImmutableArray<ModEntry>> CheckModUpdatesAsync(Guid instanceId, CancellationToken ct = default)
    {
        var inst = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        var mods = await GetModsAsync(instanceId, ct).ConfigureAwait(false);
        var locked = ReadPlans(inst).Locked;
        var updates = await CheckLocalUpdatesAsync(inst, mods, null, ct).ConfigureAwait(false);
        return locked.Count == 0 ? updates : [.. updates.Select(m => locked.Contains(m.Id)
            ? m with { AvailableUpdateVersion = null, UpdateDownloadUrl = null } : m)];
    }

    private async Task<bool> AllowLocalUpdatesAsync(Guid id, CancellationToken ct) =>
        !(await _versionSettings.GetAsync(id, ct).ConfigureAwait(false)).DisableModUpdateCheck;

    private async Task RequireUpdatesEnabledAsync(Guid id, CancellationToken ct)
    {
        if (!await AllowLocalUpdatesAsync(id, ct).ConfigureAwait(false))
            throw new InvalidOperationException("此版本已禁止更新，请在版本设置中开启更新。");
    }

    private async Task<ImmutableArray<ModEntry>> CheckLocalUpdatesAsync(GameInstance inst, ImmutableArray<ModEntry> mods,
        InstanceResourceKind? kind, CancellationToken ct)
    {
        if (mods.IsEmpty) return mods;
        if (mods.Length > 200)
        {
            var result = ImmutableArray.CreateBuilder<ModEntry>(mods.Length);
            foreach (var chunk in mods.Chunk(200))
            {
                ct.ThrowIfCancellationRequested();
                result.AddRange(await CheckLocalUpdatesAsync(inst, [.. chunk], kind, ct).ConfigureAwait(false));
            }
            return result.MoveToImmutable();
        }

        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var hashMap = new Dictionary<string, ModEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in mods)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using var fs = File.OpenRead(m.FilePath);
                var hash = Convert.ToHexString(await SHA1.HashDataAsync(fs, ct).ConfigureAwait(false)).ToLowerInvariant();
                hashes[m.FilePath] = hash;
                hashMap.TryAdd(hash, m);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        if (hashMap.Count == 0) return mods;

        var loaderNames = inst.Loaders
            .Select(l => l.Type switch { LoaderType.Cleanroom => "forge", LoaderType.LegacyFabric => "fabric", _ => l.Type.ToString().ToLowerInvariant() })
            .Where(l => l is "fabric" or "neoforge" or "forge" or "quilt")
            .Distinct()
            .ToArray();
        loaderNames = kind switch
        {
            InstanceResourceKind.DataPack => ["datapack"],
            InstanceResourceKind.ShaderPack => ["optifine", "iris", "vanilla", "canvas"],
            InstanceResourceKind.ResourcePack or InstanceResourceKind.Schematic => ["minecraft"],
            _ => loaderNames.Length == 0 ? ["fabric", "neoforge", "forge"] : loaderNames
        };

        var payload = JsonSerializer.Serialize(new
        {
            hashes = hashMap.Keys.ToArray(),
            algorithm = "sha1",
            loaders = loaderNames,
            game_versions = new[] { inst.GameVersion }
        });

        var updatedByPath = new Dictionary<string, ModEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var (hash, local) in hashMap)
            updatedByPath[local.FilePath] = local with { CurrentSha1 = hash };
        var matchedOnModrinth = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var localModrinthDates = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        try
        {
            // PCL Update.cs: fetch local version_files first to get local date_published and prevent false downgrades!
            var lookupPayload = JsonSerializer.Serialize(new { hashes = hashMap.Keys.ToArray(), algorithm = "sha1" });
            using var lookupReq = new HttpRequestMessage(HttpMethod.Post, "https://api.modrinth.com/v2/version_files")
            {
                Content = new StringContent(lookupPayload, Encoding.UTF8, "application/json")
            };
            lookupReq.Headers.UserAgent.ParseAdd(LauncherRelease.UserAgent);
            using var lookupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lookupCts.CancelAfter(TimeSpan.FromSeconds(8));
            using var lookupResp = await _http.SendAsync(lookupReq, lookupCts.Token).ConfigureAwait(false);
            if (lookupResp.IsSuccessStatusCode)
            {
                using var lDoc = JsonDocument.Parse(await lookupResp.Content.ReadAsStringAsync(lookupCts.Token).ConfigureAwait(false));
                foreach (var prop in lDoc.RootElement.EnumerateObject())
                {
                    if (hashMap.TryGetValue(prop.Name, out var match)
                        && prop.Value.TryGetProperty("project_id", out var projectId) && projectId.GetString() is { Length: > 0 } id)
                    {
                        matchedOnModrinth.Add(match.FilePath);
                        updatedByPath[match.FilePath] = updatedByPath[match.FilePath] with
                        {
                            ProjectSource = "Modrinth", ProjectId = id,
                            ProjectVersion = prop.Value.TryGetProperty("version_number", out var localVersion) ? localVersion.GetString() : null
                        };
                    }
                    if (prop.Value.TryGetProperty("date_published", out var dp)
                        && DateTimeOffset.TryParse(dp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedDate))
                    {
                        localModrinthDates[prop.Name] = parsedDate;
                        if (match is not null)
                            updatedByPath[match.FilePath] = updatedByPath[match.FilePath] with { ProjectPublishedAt = parsedDate };
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }

        // Project identification is also used when sharing or adding local files to favorites.
        var allowUpdates = await AllowLocalUpdatesAsync(inst.Id, ct).ConfigureAwait(false);
        if (allowUpdates)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.modrinth.com/v2/version_files/update")
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                req.Headers.UserAgent.ParseAdd(LauncherRelease.UserAgent);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false));
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (!hashMap.TryGetValue(prop.Name, out var localMod)) continue;
                        matchedOnModrinth.Add(localMod.FilePath);
                        var verObj = prop.Value;
                        if (verObj.TryGetProperty("game_versions", out var games) && games.ValueKind == JsonValueKind.Array
                            && !games.EnumerateArray().Any(v => v.GetString() == inst.GameVersion)) continue;
                        if (verObj.TryGetProperty("loaders", out var loaders) && loaders.ValueKind == JsonValueKind.Array
                            && loaders.GetArrayLength() > 0 && !loaders.EnumerateArray().Any(v => loaderNames.Contains(v.GetString(), StringComparer.OrdinalIgnoreCase)))
                            continue;
                        if (verObj.TryGetProperty("project_id", out var remoteProject) && remoteProject.GetString() is { Length: > 0 } projectId)
                        {
                            var current = updatedByPath[localMod.FilePath];
                            if (current.ProjectId is not null && current.ProjectId != projectId) continue;
                            updatedByPath[localMod.FilePath] = current with { ProjectSource = "Modrinth", ProjectId = projectId };
                        }
                        var remoteVer = verObj.TryGetProperty("version_number", out var vn) ? vn.GetString() : null;
                        if (!verObj.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array || files.GetArrayLength() == 0)
                            continue;

                        // Prevent downgrading a newer local/beta build to an older release
                        if (localModrinthDates.TryGetValue(prop.Name, out var localDate)
                            && verObj.TryGetProperty("date_published", out var rdp)
                            && DateTimeOffset.TryParse(rdp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var remoteDate)
                            && remoteDate <= localDate)
                            continue;

                        var primary = files.EnumerateArray().FirstOrDefault(f => f.TryGetProperty("primary", out var p) && p.GetBoolean());
                        if (primary.ValueKind != JsonValueKind.Object) primary = files[0];
                        var remoteSha1 = primary.TryGetProperty("hashes", out var h) && h.TryGetProperty("sha1", out var s1) ? s1.GetString() : null;
                        if (string.Equals(remoteSha1, prop.Name, StringComparison.OrdinalIgnoreCase)) continue; // Already latest!

                        var url = primary.TryGetProperty("url", out var u) ? u.GetString() : null;
                        var fn = primary.TryGetProperty("filename", out var fEl) ? fEl.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(fn))
                            updatedByPath[localMod.FilePath] = updatedByPath[localMod.FilePath] with
                            {
                                AvailableUpdateVersion = remoteVer ?? "新版", UpdateDownloadUrl = url, UpdateFileName = fn,
                                UpdateSha1 = remoteSha1,
                                UpdateSize = primary.TryGetProperty("size", out var size) && size.TryGetInt64(out var len) && len > 0 ? len : null
                            };
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch { }
        }

        // Fallback to CurseForge MurmurHash2 fingerprint batch check for mods unmatched on Modrinth
        var unmatchedMods = hashMap.Values.Where(m => !matchedOnModrinth.Contains(m.FilePath)).ToList();
        if (unmatchedMods.Count > 0)
        {
            await CheckCurseForgeFingerprintUpdatesAsync(inst, unmatchedMods, updatedByPath, kind, allowUpdates, ct).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        return mods.Select(mod =>
        {
            if (!hashes.TryGetValue(mod.FilePath, out var hash)) return mod;
            var match = updatedByPath[hashMap[hash].FilePath];
            return mod with
            {
                CurrentSha1 = hash, ProjectSource = match.ProjectSource, ProjectId = match.ProjectId,
                ProjectVersion = match.ProjectVersion, ProjectPublishedAt = match.ProjectPublishedAt,
                AvailableUpdateVersion = match.AvailableUpdateVersion, UpdateDownloadUrl = match.UpdateDownloadUrl,
                UpdateFileName = match.UpdateFileName, UpdateFingerprint = match.UpdateFingerprint,
                UpdateSha1 = match.UpdateSha1, UpdateSize = match.UpdateSize
            };
        }).ToImmutableArray();
    }

    /// <summary>
    /// Computes the CurseForge MurmurHash2 (seed=1) fingerprint after stripping ASCII whitespace bytes (0x09, 0x0A, 0x0D, 0x20).
    /// </summary>
    internal static uint ComputeCurseForgeFingerprint(ReadOnlySpan<byte> data)
    {
        var hash = new Fingerprint(Fingerprint.Size(data));
        hash.Append(data);
        return hash.Value;
    }

    private async Task CheckCurseForgeFingerprintUpdatesAsync(
        GameInstance inst,
        List<ModEntry> unmatchedMods,
        Dictionary<string, ModEntry> updatedByPath,
        InstanceResourceKind? kind, bool allowUpdates, CancellationToken ct)
    {
        var fpMap = new Dictionary<uint, ModEntry>();
        var collisions = new HashSet<uint>();
        foreach (var m in unmatchedMods)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(m.FilePath);
                var asset = await HashAssetAsync(new ExportSource(m.FilePath, m.FileName, info.Length, info.LastWriteTimeUtc),
                    curse: true, modrinth: false, ct).ConfigureAwait(false);
                if (!fpMap.TryAdd(asset.Fingerprint, m)) collisions.Add(asset.Fingerprint);
                updatedByPath[m.FilePath] = m with { CurrentSha1 = asset.Sha1 };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        foreach (var fp in collisions) fpMap.Remove(fp);
        if (fpMap.Count == 0) return;

        var loaderTags = kind is not null ? Array.Empty<string>() : inst.Loaders
            .Select(l => l.Type switch
            {
                LoaderType.Forge or LoaderType.Cleanroom => "Forge",
                LoaderType.NeoForge => "NeoForge",
                LoaderType.Fabric or LoaderType.LegacyFabric => "Fabric",
                LoaderType.Quilt => "Quilt",
                _ => null
            })
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        const string apiRoot = "https://mod.mcimirror.top";
        var cfUrl = apiRoot + "/curseforge/v1/fingerprints/432";

        try
        {
            var cfPayload = JsonSerializer.Serialize(new { fingerprints = fpMap.Keys.ToArray() });
            using var req = new HttpRequestMessage(HttpMethod.Post, cfUrl)
            {
                Content = new StringContent(cfPayload, Encoding.UTF8, "application/json")
            };
            req.Headers.UserAgent.ParseAdd(LauncherRelease.UserAgent);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(12));
            using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false));
            if (!doc.RootElement.TryGetProperty("data", out var dataEl) ||
                !dataEl.TryGetProperty("exactMatches", out var matchesEl) ||
                matchesEl.ValueKind != JsonValueKind.Array)
                return;

            foreach (var match in matchesEl.EnumerateArray())
            {
                if (!match.TryGetProperty("file", out var localFileEl) || localFileEl.ValueKind != JsonValueKind.Object)
                    continue;
                if (!localFileEl.TryGetProperty("fileFingerprint", out var fpEl) || !fpEl.TryGetUInt32(out var localFp))
                    continue;
                if (!fpMap.TryGetValue(localFp, out var localMod)) continue;
                if (localFileEl.TryGetProperty("hashes", out var exactHashes) && exactHashes.ValueKind == JsonValueKind.Array
                    && exactHashes.EnumerateArray().Any(x => x.TryGetProperty("algo", out var alg) && alg.ToString() == "1"
                        && x.TryGetProperty("value", out var digest) && !string.Equals(digest.GetString(),
                            updatedByPath[localMod.FilePath].CurrentSha1, StringComparison.OrdinalIgnoreCase))) continue;

                if (localFileEl.TryGetProperty("modId", out var cfProjectId) || match.TryGetProperty("id", out cfProjectId))
                    updatedByPath[localMod.FilePath] = updatedByPath[localMod.FilePath] with
                        { ProjectSource = "CurseForge", ProjectId = cfProjectId.ToString() };
                var localFileId = localFileEl.TryGetProperty("id", out var lid) && lid.TryGetInt64(out var lidVal) ? lidVal : 0L;
                DateTimeOffset? localDate = localFileEl.TryGetProperty("fileDate", out var ldEl) &&
                    DateTimeOffset.TryParse(ldEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedLd)
                    ? parsedLd
                    : null;

                updatedByPath[localMod.FilePath] = updatedByPath[localMod.FilePath] with
                {
                    ProjectPublishedAt = localDate,
                    ProjectVersion = localFileEl.TryGetProperty("displayName", out var label) ? label.GetString() : null
                };
                if (!allowUpdates || !match.TryGetProperty("latestFiles", out var latestEl) || latestEl.ValueKind != JsonValueKind.Array)
                    continue;

                var candidates = new List<(long Id, uint Fingerprint, DateTimeOffset Date, int ReleaseType, bool LoaderMatched, string VersionLabel, string Url, string FileName, string? Sha1, long? Size)>();
                foreach (var cf in latestEl.EnumerateArray())
                {
                    if (!cf.TryGetProperty("gameVersions", out var gvEl) || gvEl.ValueKind != JsonValueKind.Array)
                        continue;
                    var tags = gvEl.EnumerateArray()
                        .Where(x => x.ValueKind == JsonValueKind.String)
                        .Select(x => x.GetString()!)
                        .ToList();
                    if (!tags.Contains(inst.GameVersion, StringComparer.OrdinalIgnoreCase))
                        continue;

                    var loaderMatched = loaderTags.Length == 0 ||
                        tags.Any(t => loaderTags.Contains(t, StringComparer.OrdinalIgnoreCase));
                    var hasAnyLoaderTag = tags.Any(t =>
                        t.Equals("Forge", StringComparison.OrdinalIgnoreCase) ||
                        t.Equals("NeoForge", StringComparison.OrdinalIgnoreCase) ||
                        t.Equals("Fabric", StringComparison.OrdinalIgnoreCase) ||
                        t.Equals("Quilt", StringComparison.OrdinalIgnoreCase));
                    if (loaderTags.Length > 0 && hasAnyLoaderTag && !loaderMatched)
                        continue;

                    var fn = cf.TryGetProperty("fileName", out var fnEl) ? fnEl.GetString() : null;
                    var cid = cf.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out var idVal) ? idVal : 0L;
                    var url = cf.TryGetProperty("downloadUrl", out var uEl) ? uEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(url) && cid > 0 && !string.IsNullOrWhiteSpace(fn))
                        url = BuildCurseForgeCdnFallbackUrl((int)cid, fn!);
                    if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(fn))
                        continue;

                    var cfp = cf.TryGetProperty("fileFingerprint", out var cfpEl) && cfpEl.TryGetUInt32(out var cfpVal) ? cfpVal : 0u;
                    var relType = cf.TryGetProperty("releaseType", out var rtEl) && rtEl.TryGetInt32(out var rtVal) ? rtVal : 2;
                    var cDate = cf.TryGetProperty("fileDate", out var cdEl) &&
                        DateTimeOffset.TryParse(cdEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedCd)
                        ? parsedCd
                        : DateTimeOffset.MinValue;
                    var disp = cf.TryGetProperty("displayName", out var dEl) ? dEl.GetString() : null;
                    var verLabel = !string.IsNullOrWhiteSpace(disp) ? disp! : Path.GetFileNameWithoutExtension(fn);

                    var size = cf.TryGetProperty("fileLength", out var fl) && fl.TryGetInt64(out var length) && length > 0 ? length : (long?)null;
                    string? sha1 = null;
                    if (cf.TryGetProperty("hashes", out var hashes) && hashes.ValueKind == JsonValueKind.Array)
                        foreach (var hash in hashes.EnumerateArray())
                            if (hash.TryGetProperty("algo", out var algo) && algo.ToString() == "1" && hash.TryGetProperty("value", out var value))
                                sha1 = value.GetString();
                    candidates.Add((cid, cfp, cDate, relType, loaderMatched, verLabel, url, fn, sha1, size));
                }

                var best = candidates
                    .OrderByDescending(c => c.LoaderMatched)
                    .ThenBy(c => c.ReleaseType == 1 ? 0 : 1)
                    .ThenByDescending(c => c.Date)
                    .ThenByDescending(c => c.Id)
                    .FirstOrDefault();

                if (best.Url is null) continue;
                if (best.Fingerprint == localFp || (localFileId > 0 && best.Id == localFileId)) continue;
                if (localDate.HasValue && best.Date != DateTimeOffset.MinValue && best.Date <= localDate.Value) continue;

                updatedByPath[localMod.FilePath] = updatedByPath[localMod.FilePath] with
                {
                    AvailableUpdateVersion = best.VersionLabel, UpdateDownloadUrl = best.Url, UpdateFileName = best.FileName,
                    UpdateFingerprint = best.Fingerprint > 0 ? best.Fingerprint : null, UpdateSha1 = best.Sha1, UpdateSize = best.Size
                };
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch { }
    }

    public async Task<int> UpdateAllModsAsync(Guid instanceId, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        await RequireUpdatesEnabledAsync(instanceId, ct).ConfigureAwait(false);
        var checkedMods = await CheckModUpdatesAsync(instanceId, ct).ConfigureAwait(false);
        return await UpdateBatchAsync(instanceId, checkedMods.Where(m => m.HasUpdate).ToArray(), progress, ct).ConfigureAwait(false);
    }

    public async Task<int> ImportLocalFilesAsync(Guid instanceId, IEnumerable<string> filePaths, CancellationToken ct = default, LocalFileImport? target = null)
    {
        using var usage = _instances.UseForDownload(instanceId);
        var inst = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        using var ownership = GamePathGuard.ForContent(inst);
        var count = 0;
        foreach (var raw in filePaths)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(raw) || !File.Exists(raw)) continue;
            var ext = Path.GetExtension(raw).ToLowerInvariant();
            if (ext is ".zip" or ".mrpack" or ".rar" && IsModpackArchive(raw))
            {
                await InstallModpackAsync(raw, ct: ct).ConfigureAwait(false);
                count++;
                continue;
            }
            var fileName = Path.GetFileName(raw);
            string targetSub = ext switch
            {
                ".jar" or ".litemod" => "mods",
                ".disabled" or ".old" when Path.GetExtension(EnabledModName(fileName)).ToLowerInvariant()
                    is ".jar" or ".litemod" or ".zip" => "mods",
                ".litematic" or ".schem" or ".schematic" or ".nbt" => "schematics",
                ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp" => "screenshots",
                ".zip" when target?.Kind is InstanceResourceKind.ResourcePack or InstanceResourceKind.ShaderPack => ResourceFolder(target.Kind.Value),
                ".zip" => GuessZipDestination(raw),
                _ => ""
            };
            if (string.IsNullOrEmpty(targetSub)) continue;
            if (targetSub == "mods") RequireNoModTrial(inst);
            var destDir = targetSub == "schematics" ? SchematicDirectory(inst, target?.SchematicFolder)
                : DirectChild(inst.GameDirectory, Path.Combine(inst.GameDirectory, targetSub), "导入目录无效。");
            Directory.CreateDirectory(destDir);
            var name = targetSub == "mods" && target?.EnableMods == true ? EnabledModName(fileName) : fileName;
            await ImportLocalFileAsync(raw, destDir, ct, name).ConfigureAwait(false);
            count++;
        }
        return count;
    }

    private static string GetEntryPrefix(string entryFullName, string fileName)
    {
        var norm = entryFullName.Replace('\\', '/');
        return norm.Length > fileName.Length ? norm[..^fileName.Length] : "";
    }

    private static bool HasJsonProperty(ZipArchiveEntry entry, string propName)
    {
        using var doc = ReadManifest(entry);
        return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(propName, out _);
    }

    private static bool TryReadIntProp(JsonElement el, string primary, string secondary, out int value)
    {
        value = 0;
        if (el.TryGetProperty(primary, out var p) || el.TryGetProperty(secondary, out p))
        {
            if (p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out value)) return true;
            if (p.ValueKind == JsonValueKind.String && int.TryParse(p.GetString(), out value)) return true;
        }
        return false;
    }

    private async Task<bool> DownloadFileWithVerificationAsync(
        IReadOnlyList<string> urls, string destinationPath, string? expectedSha1, long? expectedSize, CancellationToken ct,
        bool verifyJar = false, Action<long, long?>? reportBytes = null, long maxBytes = long.MaxValue)
    {
        var policy = (await _settings.GetAsync(ct).ConfigureAwait(false)).Download;
        urls = DownloadNetworkPolicy.ExpandFileUrls(urls, policy);
        if (urls.Count == 0) return false;
        using var scope = InstallTransferScope.Current is null
            ? new InstallTransferScope(_ => Task.CompletedTask, _contentLimiter, policy.BandwidthLimitKbps) : null;
        var partial = destinationPath + ".part-" + Guid.NewGuid().ToString("N");
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                foreach (var url in urls)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        await InstallTransferScope.WaitAsync(ct).ConfigureAwait(false);
                        if (File.Exists(partial)) File.Delete(partial);
                        using var slot = await TransferSlot.AcquireAsync(_launcherFactory.Connections(policy),
                            InstallTransferScope.WaitAsync, ct).ConfigureAwait(false);
                        using var req = new HttpRequestMessage(HttpMethod.Get, url);
                        req.Headers.UserAgent.ParseAdd(LauncherRelease.UserAgent);
                        DownloadNetworkPolicy.ApplyHttpVersion(req, policy.HttpMode, smallOrBatch: expectedSize is null or < 1048576);
                        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        headerCts.CancelAfter(TimeSpan.FromSeconds(DownloadNetworkPolicy.IsMirror(req.RequestUri!) ? 8 : 20));
                        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token).ConfigureAwait(false);
                        if (!resp.IsSuccessStatusCode) continue;

                        var length = expectedSize ?? resp.Content.Headers.ContentLength;
                        if (length > maxBytes || expectedSize is > 0 && resp.Content.Headers.ContentLength is { } declared &&
                            declared != expectedSize) continue;
                        long received = 0;
                        var nextReport = Environment.TickCount64;
                        void UpdateBytes(long bytes)
                        {
                            received += bytes;
                            var now = Environment.TickCount64;
                            if (now < nextReport && received != length) return;
                            nextReport = now + 120;
                            reportBytes!(received, length);
                        }
                        var transfer = InstallTransferScope.Current;
                        await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                        await using (var controlled = new TaskControlledHttpHandler.TaskControlledReadStream(src, ct, slot.WaitAsync,
                            transfer?.BytesReceived, transfer?.Limiter, transfer?.LimitKbps ?? 0))
                        await using (var dst = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                            await VerifiedTransfer.CopyAsync(controlled, dst, length, expectedSha1?.Trim(), ct,
                                reportBytes is null ? null : UpdateBytes, maxBytes).ConfigureAwait(false);
                        slot.Dispose();
                        if (verifyJar && !IsJarArchive(partial)) continue;
                        ct.ThrowIfCancellationRequested();
                        File.Move(partial, destinationPath, overwrite: true);
                        return true;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch { }
                }
                if (attempt == 0)
                    await Task.Delay(350, ct).ConfigureAwait(false);
            }
            return false;
        }
        finally
        {
            try { if (File.Exists(partial)) File.Delete(partial); } catch { }
        }
    }

    private async Task<GameInstallWorkspace> BeginImportAsync(string? root, string name, string mcVersion, List<LoaderInfo> loaders, CancellationToken ct)
    {
        root ??= (await _settings.GetAsync(ct).ConfigureAwait(false)).Download.DefaultMinecraftDirectory;
        var safeName = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(safeName)) safeName = $"Minecraft {mcVersion}";
        return GameInstallWorkspace.Create(root, safeName, mcVersion,
            loaders.DistinctBy(x => x.Type).ToImmutableArray(), autoRename: true);
    }

    private async Task<GameInstance> FinishImportAsync(GameInstallWorkspace workspace, IProgress<OperationProgress>? progress,
        CancellationToken ct, string? packVersion = null, VersionSetup? initialSetup = null, MmcPatches? patches = null, ModpackProject? project = null)
    {
        var inst = workspace.Instance;
        if (_prepareImportedRuntime is not null)
            await _prepareImportedRuntime(inst, inst.Loaders, progress, ct).ConfigureAwait(false);
        else
            inst = await PrepareRuntimeAsync(workspace, inst.Loaders, progress, ct, patches).ConfigureAwait(false);
        inst = inst with
        {
            ModpackVersion = ModpackProject.Label(packVersion),
            Modpack = project is null ? null : ModpackProject.From(project.Source, project.Id, project.Title)
        };
        await InstallTransferScope.BeginCommitAsync(ct).ConfigureAwait(false);
        return await _instances.CommitInstallationAsync(inst, workspace.TargetDirectory, forceIsolation: true, ct, initialSetup).ConfigureAwait(false);
    }

    private async Task<GameInstance> PrepareRuntimeAsync(GameInstallWorkspace workspace,
        ImmutableArray<LoaderInfo> declared, IProgress<OperationProgress>? progress, CancellationToken ct,
        MmcPatches? patches = null, int coreStart = 78)
    {
        var instance = workspace.Instance;
        var settings = await _settings.GetAsync(ct).ConfigureAwait(false);
        var loaders = declared.Where(x => x.Type != LoaderType.Vanilla).DistinctBy(x => x.Type).ToArray();
        var coreEnd = loaders.Length == 0 ? 94 : 84;
        progress?.Report(new("准备游戏核心", coreStart, 100, $"正在校验 Minecraft {instance.GameVersion} 核心文件…"));
        var transfer = InstallTransferScope.Current;
        using (var configuredLauncher = _launcherFactory.Create(workspace.CreateGamePath(), settings, ct,
            transfer?.WaitIfPaused, transfer?.BytesReceived, transfer?.Limiter))
            await GameCoreInstallService.VerifyFilesAsync(configuredLauncher.Launcher, instance.GameVersion, progress, coreStart, coreEnd, ct,
                workspace, settings.Download.FixAuthlib).ConfigureAwait(false);

        var resolved = new List<LoaderInfo> { new(LoaderType.Vanilla, instance.GameVersion) };
        for (var index = 0; index < loaders.Length; index++)
        {
            await InstallTransferScope.WaitAsync(ct).ConfigureAwait(false);
            var loader = loaders[index];
            var loaderProgress = progress is null ? null : new LoaderPhaseProgress(progress, index, loaders.Length);
            loaderProgress?.Report(new("准备加载器", 84, 100, $"正在准备 {loader.Type} {loader.Version}…"));
            if (loader.Type == LoaderType.OptiFine && declared.Any(l => l.Type is not (LoaderType.Vanilla or LoaderType.OptiFine)))
            {
                var patch = string.IsNullOrWhiteSpace(loader.Version) || loader.Version.Equals("latest", StringComparison.OrdinalIgnoreCase)
                    ? await ResolveLatestLoaderVersionAsync(loader.Type, instance.GameVersion, "latest", ct).ConfigureAwait(false)
                    : loader.Version;
                await InstallOptiFineAsModAsync(instance.Directory, instance.GameVersion, patch, ct,
                    declared.Any(l => l.Type == LoaderType.LiteLoader)).ConfigureAwait(false);
                resolved.Add(loader with { Version = patch });
                continue;
            }
            var installed = await InstallLoaderInDirectoryAsync(workspace.RuntimeDirectory, instance.GameVersion,
                loader.Type, string.IsNullOrWhiteSpace(loader.Version) ? "latest" : loader.Version, loaderProgress, ct).ConfigureAwait(false);
            resolved.Add(installed);
        }
        await InstallTransferScope.WaitAsync(ct).ConfigureAwait(false);
        progress?.Report(new("生成启动配置", 96, 100, "正在生成游戏启动配置…"));
        var result = instance with { Loaders = resolved.ToImmutableArray() };
        await WriteVersionProfileAsync(workspace.RuntimeDirectory, result, requireBase: true, ct).ConfigureAwait(false);
        if (patches is not null) await ApplyMmcPatchesAsync(workspace, patches, ct).ConfigureAwait(false);
        workspace.PublishLibraries(ct);
        progress?.Report(new("加载器准备完成", 96, 100, "游戏核心与加载器文件已就绪。"));
        return result;
    }

    private sealed class LoaderPhaseProgress(IProgress<OperationProgress> parent, int index, int count) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value)
        {
            var local = InstallationProgress.LoaderPercent(value);
            var percent = 84 + (12 * index + Math.Clamp(local - 84, 0, 12)) / count;
            parent.Report(value with { Completed = (long)Math.Round(percent * 1000), Total = 100000 });
        }
    }

    private sealed record CurseFileMeta(string Url, string FileName, string Folder, string? Sha1, long? Size,
        string? Version, ImmutableArray<ResourceDependency> Dependencies, ImmutableArray<RelatedReference> AdditionalRelations);

    private async Task<Dictionary<int, CurseFileMeta>> ResolveCurseFilesAsync(IEnumerable<int> ids, CancellationToken ct)
    {
        const string apiRoot = "https://mod.mcimirror.top";
        var resolvedMeta = new Dictionary<int, CurseFileMeta>();
        foreach (var batchIds in ids.Distinct().Chunk(100))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var batchPayload = JsonSerializer.Serialize(new { fileIds = batchIds });
                using var batchReq = new HttpRequestMessage(HttpMethod.Post, apiRoot + "/curseforge/v1/mods/files")
                {
                    Content = new StringContent(batchPayload, Encoding.UTF8, "application/json")
                };
                batchReq.Headers.TryAddWithoutValidation("User-Agent", LauncherRelease.UserAgent);
                using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                batchCts.CancelAfter(TimeSpan.FromSeconds(25));
                using var batchResp = await _http.SendAsync(batchReq, batchCts.Token).ConfigureAwait(false);
                if (!batchResp.IsSuccessStatusCode) break;
                using var doc = JsonDocument.Parse(await batchResp.Content.ReadAsStringAsync(batchCts.Token).ConfigureAwait(false));
                var arr = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("data", out var d) ? d : doc.RootElement;
                if (arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var fObj in arr.EnumerateArray())
                        TryRecordCurseForgeFileMeta(fObj, resolvedMeta);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException or IOException or InvalidOperationException) { break; }
        }
        return resolvedMeta;
    }

    private async Task<CurseFileMeta> GetCurseFileAsync((int Project, int File, string? Folder, bool Required) item,
        Dictionary<int, CurseFileMeta> resolvedMeta, CancellationToken ct)
    {
        const string apiRoot = "https://mod.mcimirror.top";
        if (!resolvedMeta.TryGetValue(item.File, out var meta))
        {
            var metaUrl = $"{apiRoot}/curseforge/v1/mods/{item.Project}/files/{item.File}";
            using var metaReq = new HttpRequestMessage(HttpMethod.Get, metaUrl);
            metaReq.Headers.TryAddWithoutValidation("User-Agent", LauncherRelease.UserAgent);
            using var mResp = await _http.SendAsync(metaReq, ct).ConfigureAwait(false);
            if (mResp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await mResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                var data = doc.RootElement.TryGetProperty("data", out var d) ? d : doc.RootElement;
                var tmpDict = new Dictionary<int, CurseFileMeta>();
                TryRecordCurseForgeFileMeta(data, tmpDict);
                tmpDict.TryGetValue(item.File, out meta);
            }
        }
        if (meta is null || string.IsNullOrWhiteSpace(meta.Url) || string.IsNullOrWhiteSpace(meta.FileName))
            throw new InvalidDataException("没有可用的文件信息");
        VersionProfile.RequireName(meta.FileName);
        return meta;
    }

    private async Task DownloadCurseForgeFilesAsync(
        IEnumerable<(int Project, int File, string? Folder, bool Required)> files,
        string instanceDir,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        var list = files.ToList();
        if (list.Count == 0) return;

        var resolvedMeta = await ResolveCurseFilesAsync(list.Select(x => x.File), ct).ConfigureAwait(false);

        var failures = new ConcurrentBag<string>();
        var paths = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var instDirFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(instanceDir));
        await ForEachPackFileAsync(list, async (item, token) =>
        {
            try
            {
                var meta = await GetCurseFileAsync(item, resolvedMeta, token).ConfigureAwait(false);
                var folder = item.Folder ?? meta.Folder;
                var rel = PackPath(folder.TrimEnd('/') + "/" + meta.FileName);
                var target = Path.GetFullPath(Path.Combine(instDirFull, rel));
                if (!target.StartsWith(instDirFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("整合包文件路径超出实例目录。");
                if (!paths.TryAdd(target, item.File))
                {
                    failures.Add($"重复文件：{rel}");
                    return;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (!await DownloadFileWithVerificationAsync([meta.Url], target, meta.Sha1, meta.Size, token,
                        maxBytes: MaxPackFile).ConfigureAwait(false))
                    throw new IOException($"{meta.FileName} 下载或校验失败");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                if (item.Required) failures.Add($"{item.Project}/{item.File}（{ex.Message}）");
            }
        }, progress, ct).ConfigureAwait(false);
        if (!failures.IsEmpty)
            throw new IOException($"整合包有 {failures.Count} 个必需文件获取失败：{string.Join("、", failures.Take(3))}");
    }

    internal static string BuildCurseForgeCdnFallbackUrl(int fileId, string fileName) =>
        $"https://edge.forgecdn.net/files/{fileId / 1000}/{fileId % 1000}/{Uri.EscapeDataString(fileName)}";

    private static void TryRecordCurseForgeFileMeta(
        JsonElement data,
        Dictionary<int, CurseFileMeta> map)
    {
        if (data.ValueKind != JsonValueKind.Object) return;
        if (!data.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out var fileId)) return;
        var filename = data.TryGetProperty("fileName", out var f) ? f.GetString() : null;
        if (string.IsNullOrWhiteSpace(filename)) return;
        var url = data.TryGetProperty("downloadUrl", out var u) ? u.GetString() : null;
        if (string.IsNullOrWhiteSpace(url))
            url = BuildCurseForgeCdnFallbackUrl(fileId, filename!);

        string? sha1 = null;
        if (data.TryGetProperty("hashes", out var hashes) && hashes.ValueKind == JsonValueKind.Array)
        {
            foreach (var h in hashes.EnumerateArray())
            {
                if (h.TryGetProperty("algo", out var a) && a.TryGetInt32(out var algo) && algo == 1
                    && h.TryGetProperty("value", out var v))
                {
                    sha1 = v.GetString();
                    break;
                }
            }
        }

        // PCL-style modules[] folder routing
        var folder = "mods/";
        if (data.TryGetProperty("modules", out var mods) && mods.ValueKind == JsonValueKind.Array)
        {
            var names = mods.EnumerateArray()
                .Select(m => m.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "")
                .ToArray();
            if (names.Any(n => n.Equals("level.dat", StringComparison.OrdinalIgnoreCase)))
                folder = "saves/";
            else if (names.Any(n => n.Equals("pack.mcmeta", StringComparison.OrdinalIgnoreCase))
                && !filename!.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                folder = "resourcepacks/";
            else if (names.Any(n => n.Equals("shaders", StringComparison.OrdinalIgnoreCase))
                && filename!.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                folder = "shaderpacks/";
        }
        var extras = new List<RelatedReference>();
        map[fileId] = new(url!, filename!, folder, sha1,
            long.TryParse(PackText(data, "fileLength"), out var size) && size > 0 ? size : null,
            PackText(data, "displayName"), DownloadCenterService.ParseCurseForgeDependencies(data, extras), [.. extras]);
    }

    public async Task OpenSubFolderAsync(Guid instanceId, string folderName, CancellationToken ct = default)
    {
        var inst = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        var prefix = "schematics" + Path.DirectorySeparatorChar;
        var dir = folderName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? SchematicDirectory(inst, folderName[prefix.Length..])
            : DirectChild(inst.GameDirectory, Path.Combine(inst.GameDirectory, VersionProfile.RequireName(folderName)), "目录无效。");
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
    }

    public Task OpenPathAsync(string path, CancellationToken ct = default)
    {
        if (File.Exists(path) || Directory.Exists(path))
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        return Task.CompletedTask;
    }

    public async Task<ImmutableArray<LoaderComponentState>> GetComponentsAsync(Guid instanceId, CancellationToken ct = default)
    {
        var inst = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        string? Installed(LoaderType t) => inst.Loaders.FirstOrDefault(x => x.Type == t)?.Version;

        return
        [
            new(LoaderType.Vanilla, "Minecraft 核心", inst.GameVersion, inst.GameVersion, true, IsLocked: true, Note: "基础游戏核心"),
            new(LoaderType.Forge, "Forge 加载器", Installed(LoaderType.Forge), "自动匹配推荐版", true, Note: "经典模组生态"),
            new(LoaderType.LabyMod, "LabyMod", Installed(LoaderType.LabyMod), "latest", true, Note: "需要 Microsoft 账户和 Java 21 或更高版本"),
            new(LoaderType.Cleanroom, "Cleanroom 加载器", Installed(LoaderType.Cleanroom), "latest", inst.GameVersion == "1.12.2", Note: "1.12.2 专用，0.5 及以上需要 Java 25"),
            new(LoaderType.NeoForge, "NeoForge 加载器", Installed(LoaderType.NeoForge), "自动匹配最新稳定版", MinecraftVersionHelper.IsAtLeast(inst.GameVersion, "1.20.1"), Note: "适用于 1.20.1+ / 26.x 现代模组生态"),
            new(LoaderType.Fabric, "Fabric 加载器", Installed(LoaderType.Fabric), "自动拉取最新稳定版", MinecraftVersionHelper.IsAtLeast(inst.GameVersion, "1.14"), Note: "轻量现代模组加载器"),
            new(LoaderType.LegacyFabric, "Legacy Fabric 加载器", Installed(LoaderType.LegacyFabric), "自动拉取最新稳定版", MinecraftVersionHelper.IsLegacyFabricSupportedRange(inst.GameVersion), Note: "面向 1.3 ~ 1.13.2 旧版 Fabric 生态"),
            new(LoaderType.Quilt, "Quilt 加载器", Installed(LoaderType.Quilt), "自动拉取最新版", MinecraftVersionHelper.IsAtLeast(inst.GameVersion, "1.14"), Note: "兼容大部分 Fabric 模组"),
            new(LoaderType.OptiFine, "OptiFine 高清修复", Installed(LoaderType.OptiFine), "HD U", MinecraftVersionHelper.IsAtLeast(inst.GameVersion, "1.7.2"), Note: "高清修复与基础光影"),
            new(LoaderType.LiteLoader, "LiteLoader 加载器", Installed(LoaderType.LiteLoader), "自动匹配可用版本", MinecraftVersionHelper.IsLiteLoaderSupportedRange(inst.GameVersion), Note: "适用于 1.5.2 ~ 1.12.2 轻量模组")
        ];
    }

    public Task InstallOrUpdateComponentAsync(Guid instanceId, LoaderType type, string version, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
        => ApplyComponentsAsync(instanceId, [new LoaderInfo(type, version)], [], progress, ct);

    public async Task<LoaderInfo> InstallLoaderForGameVersionAsync(
        string gameVersion,
        LoaderType type,
        string version,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        var settings = await _settings.GetAsync(ct).ConfigureAwait(false);
        return await InstallLoaderInDirectoryAsync(settings.Download.DefaultMinecraftDirectory, gameVersion, type, version, progress, ct).ConfigureAwait(false);
    }

    public async Task<LoaderInfo> InstallLoaderInDirectoryAsync(
        string mcRoot, string gameVersion, LoaderType type, string version,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        VersionProfile.RequireName(gameVersion);
        // Vanilla is the base profile, not an installer-backed loader. Treat it
        // as an idempotent operation so callers can use the same component path
        // for both "原版" and mod-loader selections.
        if (type is LoaderType.Vanilla)
        {
            progress?.Report(new("原版核心就绪", 100, 100, $"Minecraft {gameVersion} 原版核心已准备完成。"));
            return new LoaderInfo(LoaderType.Vanilla, gameVersion);
        }

        progress?.Report(new("准备组件", 20, 100, $"正在查询 {type} ({gameVersion}) 兼容版本..."));
        var resolvedVersion = !string.IsNullOrWhiteSpace(version)
            && !string.Equals(version, "latest", StringComparison.OrdinalIgnoreCase)
            ? version.Trim()
            : await ResolveLatestLoaderVersionAsync(type, gameVersion, version, ct).ConfigureAwait(false);
        if (string.Equals(resolvedVersion, "latest", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"暂时无法获取 {gameVersion} 对应的 {type} 版本列表，请稍后重试。");
        if (type == LoaderType.Cleanroom && !string.Equals(gameVersion, "1.12.2", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Cleanroom 仅支持 Minecraft 1.12.2。");
        VersionProfile.RequireName(resolvedVersion.Replace('/', '_'));
        Directory.CreateDirectory(mcRoot);

        progress?.Report(new("安装加载器", 60, 100, $"正在安装 {type} {resolvedVersion} 并写入启动清单..."));
        switch (type)
        {
            case LoaderType.Fabric:
                await InstallProfileLoaderAsync("fabric", gameVersion, resolvedVersion, mcRoot, ct).ConfigureAwait(false);
                break;
            case LoaderType.LegacyFabric:
                await InstallProfileLoaderAsync("legacyfabric", gameVersion, resolvedVersion, mcRoot, ct).ConfigureAwait(false);
                break;
            case LoaderType.Quilt:
                await InstallProfileLoaderAsync("quilt", gameVersion, resolvedVersion, mcRoot, ct).ConfigureAwait(false);
                break;
            case LoaderType.LabyMod:
                return await InstallLabyModAsync(mcRoot, gameVersion, resolvedVersion, progress, ct).ConfigureAwait(false);
            case LoaderType.LiteLoader:
                await InstallLiteLoaderAsync(gameVersion, resolvedVersion, mcRoot, ct).ConfigureAwait(false);
                break;
            case LoaderType.Forge:
            case LoaderType.NeoForge:
            case LoaderType.Cleanroom:
            case LoaderType.OptiFine:
                await InstallJarLoaderAsync(type, gameVersion, resolvedVersion, mcRoot, progress, ct).ConfigureAwait(false);
                break;
            default:
                throw new NotSupportedException($"暂不支持安装 {type} 加载器。");
        }
        return new LoaderInfo(type, resolvedVersion);
    }

    public Task InstallOptiFineAsModAsync(string instanceDirectory, string gameVersion, string optiFineVersion, CancellationToken ct = default)
        => InstallOptiFineAsModAsync(instanceDirectory, gameVersion, optiFineVersion, ct, useLiteLoaderSubfolder: false);

    public async Task InstallOptiFineAsModAsync(string instanceDirectory, string gameVersion, string optiFineVersion, CancellationToken ct, bool useLiteLoaderSubfolder)
    {
        if (string.IsNullOrWhiteSpace(instanceDirectory) || string.IsNullOrWhiteSpace(gameVersion) || string.IsNullOrWhiteSpace(optiFineVersion))
            return;

        var modsDir = useLiteLoaderSubfolder
            ? Path.Combine(instanceDirectory, "mods", gameVersion)
            : Path.Combine(instanceDirectory, "mods");
        Directory.CreateDirectory(modsDir);
        var fileName = OptiFineModName(gameVersion, optiFineVersion);
        var target = Path.Combine(modsDir, fileName);

        var preferOfficial = await PreferOfficialMirrorAsync(ct).ConfigureAwait(false);
        var urls = await BuildOptiFineDownloadUrlsAsync(gameVersion, optiFineVersion, preferOfficial, ct).ConfigureAwait(false);
        var pending = target + ".new-" + Guid.NewGuid().ToString("N");
        try
        {
            var ok = await DownloadFileWithVerificationAsync(urls, pending, null, null, ct).ConfigureAwait(false);
            if (!ok || !File.Exists(pending) || new FileInfo(pending).Length < 64 * 1024)
                throw new InvalidDataException("下载 OptiFine 文件失败或体积异常。");
            using (var zip = ZipFile.OpenRead(pending))
                if (zip.Entries.Count == 0) throw new InvalidDataException("OptiFine 文件为空。");
            ct.ThrowIfCancellationRequested();
            File.Move(pending, target, true);
            foreach (var existing in Directory.EnumerateFiles(modsDir, "*OptiFine_*.jar"))
            {
                var old = Path.GetFileName(existing);
                if (string.Equals(existing, target, StringComparison.OrdinalIgnoreCase)
                    || !(old.StartsWith("OptiFine_", StringComparison.OrdinalIgnoreCase)
                    || old.StartsWith("preview_OptiFine_", StringComparison.OrdinalIgnoreCase))) continue;
                File.Move(existing, existing + ".disabled", overwrite: true);
            }
        }
        finally { File.Delete(pending); }
    }

    public Task ResetInstanceToVanillaAsync(Guid instanceId, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
        => ApplyComponentsAsync(instanceId, [new LoaderInfo(LoaderType.Vanilla, "")], [], progress, ct);

    public async Task BindInstanceVersionProfileAsync(Guid instanceId, CancellationToken ct = default)
    {
        var inst = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        var cfg = await _settings.GetAsync(ct).ConfigureAwait(false);
        var root = inst.MinecraftRoot(cfg.Download.DefaultMinecraftDirectory);
        await WriteVersionProfileAsync(root, inst, requireBase: false, ct).ConfigureAwait(false);
    }

    internal static void StripConflictingLwjgl2Libraries(System.Text.Json.Nodes.JsonObject profile)
    {
        if (profile["libraries"] is not System.Text.Json.Nodes.JsonArray libs) return;
        var hasLwjgl3 = libs.OfType<System.Text.Json.Nodes.JsonObject>()
            .Select(o => o["name"]?.GetValue<string>() ?? "")
            .Any(n => n.StartsWith("org.lwjgl:", StringComparison.OrdinalIgnoreCase) && n.Contains(":3.", StringComparison.Ordinal));
        if (!hasLwjgl3) return;

        for (var i = libs.Count - 1; i >= 0; i--)
        {
            var name = (libs[i] as System.Text.Json.Nodes.JsonObject)?["name"]?.GetValue<string>() ?? "";
            if (name.StartsWith("org.lwjgl.lwjgl:", StringComparison.OrdinalIgnoreCase)
                || (name.StartsWith("org.lwjgl:", StringComparison.OrdinalIgnoreCase) && name.Contains(":2.", StringComparison.Ordinal)))
            {
                libs.RemoveAt(i);
            }
        }
    }

    public async Task<ImmutableArray<FabricApiVersionOption>> GetFabricApiVersionsAsync(string gameVersion, CancellationToken ct = default)
    {
        var list = await GetCompanionModVersionsAsync("fabric-api", gameVersion, forceRefresh: false, ct).ConfigureAwait(false);
        return list
            .Where(x => !string.IsNullOrWhiteSpace(x.DownloadUrl) && !string.IsNullOrWhiteSpace(x.FileName))
            .Select(x => new FabricApiVersionOption(x.Version, x.DisplayVersion, x.FileName!, x.DownloadUrl!))
            .ToImmutableArray();
    }

    public async Task<ImmutableArray<LoaderVersionOption>> GetCompanionModVersionsAsync(
        string companionKind,
        string gameVersion,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(companionKind) || string.IsNullOrWhiteSpace(gameVersion))
            return [];

        var normalizedMc = NormalizeFabricTargetMcVersion(gameVersion.Trim());
        var policy = (await _settings.GetAsync(ct).ConfigureAwait(false)).Download;
        var cacheKey = $"{companionKind.Trim().ToLowerInvariant()}|{normalizedMc}|{DownloadNetworkPolicy.CommunityMode(policy)}";
        if (!forceRefresh
            && _companionModsCache.TryGetValue(cacheKey, out var cached)
            && DateTimeOffset.UtcNow - cached.CachedAt < TimeSpan.FromMinutes(15))
            return cached.Items;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));

            ImmutableArray<LoaderVersionOption> items;
            if (string.Equals(companionKind, "optifabric", StringComparison.OrdinalIgnoreCase))
            {
                items = await FetchOptiFabricVersionsAsync(gameVersion.Trim(), cts.Token).ConfigureAwait(false);
            }
            else
            {
                var projectId = string.Equals(companionKind, "legacy-fabric-api", StringComparison.OrdinalIgnoreCase)
                    ? "9CJED7xi"
                    : "P7dR8mSH";
                var filterFabricLoader = !string.Equals(companionKind, "legacy-fabric-api", StringComparison.OrdinalIgnoreCase);
                items = await FetchModrinthCompanionVersionsAsync(projectId, normalizedMc, filterFabricLoader, cts.Token).ConfigureAwait(false);
            }

            if (!items.IsEmpty)
                _companionModsCache[cacheKey] = (DateTimeOffset.UtcNow, items);
            return items;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException ex) { throw new IOException("获取前置模组版本列表超时。", ex); }
        catch (JsonException ex) { throw new InvalidDataException("前置模组版本列表格式无效。", ex); }
    }

    private async Task<ImmutableArray<LoaderVersionOption>> FetchModrinthCompanionVersionsAsync(
        string projectId,
        string normalizedMc,
        bool filterFabricLoader,
        CancellationToken ct)
    {
        var gv = Uri.EscapeDataString($"[\"{normalizedMc}\"]");
        var url = filterFabricLoader
            ? $"https://api.modrinth.com/v2/project/{projectId}/version?game_versions={gv}&loaders=%5B%22fabric%22%5D"
            : $"https://api.modrinth.com/v2/project/{projectId}/version?game_versions={gv}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd(LauncherRelease.UserAgent);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return [];
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("前置模组版本列表格式无效。");

        var list = new List<LoaderVersionOption>();
        var firstRecommendedMarked = false;
        foreach (var v in doc.RootElement.EnumerateArray())
        {
            var id = v.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
            var verNum = v.TryGetProperty("version_number", out var vn) ? vn.GetString() ?? "" : "";
            var name = v.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? verNum : verNum;
            var verType = v.TryGetProperty("version_type", out var vtEl) ? vtEl.GetString() ?? "release" : "release";
            var isStable = string.Equals(verType, "release", StringComparison.OrdinalIgnoreCase);
            var releaseDate = v.TryGetProperty("date_published", out var dpEl) && DateTimeOffset.TryParse(dpEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)
                ? dt.ToLocalTime().ToString("yyyy-MM-dd")
                : null;

            if (!v.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array) continue;
            string? dlUrl = null;
            string? fileName = null;
            string? checksum = null;
            long? size = null;
            foreach (var f in files.EnumerateArray())
            {
                var isPrimary = f.TryGetProperty("primary", out var pEl) && pEl.ValueKind == JsonValueKind.True;
                var u = f.TryGetProperty("url", out var uEl) ? uEl.GetString() : null;
                var fn = f.TryGetProperty("filename", out var fnEl) ? fnEl.GetString() : null;
                if (!string.IsNullOrWhiteSpace(u) && !string.IsNullOrWhiteSpace(fn))
                {
                    if (!fn.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) continue;
                    dlUrl = u;
                    fileName = fn;
                    checksum = f.TryGetProperty("hashes", out var hashes) && hashes.ValueKind == JsonValueKind.Object
                        && hashes.TryGetProperty("sha1", out var hash) ? hash.GetString() : null;
                    size = f.TryGetProperty("size", out var length) && length.TryGetInt64(out var bytes) ? bytes : null;
                    if (isPrimary) break;
                }
            }
            if (string.IsNullOrWhiteSpace(dlUrl) || string.IsNullOrWhiteSpace(fileName)) continue;

            var cleanDisplay = CleanCompanionVersionLabel(string.IsNullOrWhiteSpace(verNum) ? name : verNum);
            var isRec = !firstRecommendedMarked && isStable;
            if (isRec) firstRecommendedMarked = true;
            var badge = isRec ? "推荐" : (isStable ? "正式版" : "测试版");
            list.Add(new LoaderVersionOption(
                string.IsNullOrWhiteSpace(id) ? cleanDisplay : id,
                cleanDisplay,
                IsStable: isStable,
                IsRecommended: isRec,
                ChannelBadge: badge,
                ReleaseDate: releaseDate,
                DownloadUrl: dlUrl,
                FileName: fileName) { DownloadSha1 = checksum, DownloadSize = size });
        }

        if (!firstRecommendedMarked && list.Count > 0)
            list[0] = list[0] with { IsRecommended = true, ChannelBadge = "推荐" };

        return list.ToImmutableArray();
    }

    private async Task<ImmutableArray<LoaderVersionOption>> FetchOptiFabricVersionsAsync(string mcVersion, CancellationToken ct)
    {
        var url = $"https://mod.mcimirror.top/curseforge/v1/mods/322385/files?pageSize=50&gameVersion={Uri.EscapeDataString(mcVersion)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", LauncherRelease.UserAgent);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return [];
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var data = doc.RootElement.TryGetProperty("data", out var d) ? d : doc.RootElement;
        if (data.ValueKind != JsonValueKind.Array) throw new InvalidDataException("OptiFabric 版本列表格式无效。");

        var entries = new List<(DateTimeOffset Date, LoaderVersionOption Option)>();
        foreach (var file in data.EnumerateArray())
        {
            var gvs = file.TryGetProperty("gameVersions", out var gv) && gv.ValueKind == JsonValueKind.Array
                ? gv.EnumerateArray().Select(x => x.GetString() ?? "").ToArray()
                : [];
            if (gvs.Length > 0 && !gvs.Contains(mcVersion, StringComparer.OrdinalIgnoreCase)) continue;
            var fn = file.TryGetProperty("fileName", out var fnEl) ? fnEl.GetString() ?? "" : "";
            var dl = file.TryGetProperty("downloadUrl", out var dlEl) ? dlEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(fn) || string.IsNullOrWhiteSpace(dl)) continue;

            var dispRaw = file.TryGetProperty("displayName", out var dnEl) ? dnEl.GetString() ?? fn : fn;
            var cleanDisp = dispRaw
                .Replace("optifabric-", "", StringComparison.OrdinalIgnoreCase)
                .Replace("OptiFabric ", "", StringComparison.OrdinalIgnoreCase)
                .Replace(".jar", "", StringComparison.OrdinalIgnoreCase)
                .Trim()
                .TrimStart('v', 'V');
            if (string.IsNullOrWhiteSpace(cleanDisp)) cleanDisp = fn;

            var relType = file.TryGetProperty("releaseType", out var rt) && rt.TryGetInt32(out var rti) ? rti : 1;
            var isStable = relType == 1;
            var fileDate = file.TryGetProperty("fileDate", out var fdEl) && DateTimeOffset.TryParse(fdEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)
                ? dt
                : DateTimeOffset.MinValue;
            var dateStr = fileDate > DateTimeOffset.MinValue ? fileDate.ToLocalTime().ToString("yyyy-MM-dd") : null;
            var id = file.TryGetProperty("id", out var idEl) ? idEl.ToString() : cleanDisp;

            entries.Add((fileDate, new LoaderVersionOption(
                id,
                cleanDisp,
                IsStable: isStable,
                IsRecommended: false,
                ChannelBadge: isStable ? "正式版" : "测试版",
                ReleaseDate: dateStr,
                DownloadUrl: dl,
                FileName: fn)
            {
                DownloadSize = file.TryGetProperty("fileLength", out var length) && length.TryGetInt64(out var bytes) ? bytes : null,
                DownloadSha1 = file.TryGetProperty("hashes", out var hashes) && hashes.ValueKind == JsonValueKind.Array
                    ? hashes.EnumerateArray().Where(h => h.TryGetProperty("algo", out var algo) && algo.TryGetInt32(out var a) && a == 1)
                        .Select(h => h.TryGetProperty("value", out var value) ? value.GetString() : null).FirstOrDefault()
                    : null
            }));
        }

        var ordered = entries.OrderByDescending(x => x.Date).Select(x => x.Option).ToList();
        var recIdx = ordered.FindIndex(x => x.IsStable);
        if (recIdx < 0 && ordered.Count > 0) recIdx = 0;
        if (recIdx >= 0)
            ordered[recIdx] = ordered[recIdx] with { IsRecommended = true, ChannelBadge = "推荐" };

        return ordered.ToImmutableArray();
    }

    private static string CleanCompanionVersionLabel(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return raw;
        var s = raw.Trim();
        var closeBracket = s.IndexOf(']');
        if (s.StartsWith('[') && closeBracket > 0 && closeBracket + 1 < s.Length)
            s = s[(closeBracket + 1)..].Trim();
        s = s.Replace("Fabric API ", "", StringComparison.OrdinalIgnoreCase)
             .Replace("Legacy Fabric API ", "", StringComparison.OrdinalIgnoreCase)
             .Trim();
        return s;
    }

    private static string NormalizeFabricTargetMcVersion(string mcVersion) =>
        mcVersion.Replace("∞", "infinite", StringComparison.Ordinal)
                 .Replace("Combat Test 7c", "1.16_combat-3", StringComparison.OrdinalIgnoreCase);

    public async Task DownloadModFileToInstanceAsync(string instanceDirectory, string downloadUrl, string fileName, CancellationToken ct = default, string? sha1 = null, long? size = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceDirectory);
        if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("模组下载链接无效。");
        var safeFile = VersionProfile.RequireName(fileName);
        if (!safeFile.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("前置模组文件必须是 jar 格式。");
        var modsDir = Path.Combine(instanceDirectory, "mods");
        Directory.CreateDirectory(modsDir);
        var target = Path.Combine(modsDir, safeFile);
        if (!await DownloadFileWithVerificationAsync([uri.AbsoluteUri], target, sha1, size, ct, verifyJar: true).ConfigureAwait(false))
            throw new InvalidDataException("模组下载或校验失败。");
    }

    public async Task<ImmutableArray<string>> GetLoaderVersionsAsync(LoaderType type, string mcVersion, CancellationToken ct = default)
    {
        var detailed = await GetDetailedLoaderVersionsAsync(type, mcVersion, forceRefresh: false, ct).ConfigureAwait(false);
        return detailed.Select(x => x.Version).Distinct(StringComparer.OrdinalIgnoreCase).ToImmutableArray();
    }

    public async Task<ImmutableArray<LoaderVersionOption>> GetDetailedLoaderVersionsAsync(
        LoaderType type,
        string mcVersion,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        if (type == LoaderType.Vanilla || string.IsNullOrWhiteSpace(mcVersion))
            return [];

        var trimmedMc = mcVersion.Trim();
        var policy = (await _settings.GetAsync(ct).ConfigureAwait(false)).Download;
        var listSource = DownloadNetworkPolicy.GameMode(policy, catalogue: true);
        var cacheKey = $"{type}|{trimmedMc}|{listSource}";
        if (!forceRefresh
            && _loaderVersionsCache.TryGetValue(cacheKey, out var cached)
            && DateTimeOffset.UtcNow - cached.CachedAt < TimeSpan.FromMinutes(15))
            return cached.Items;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(type == LoaderType.Cleanroom ? 60 : 25));
            var preferOfficial = listSource is 2 or 3;

            var items = type switch
            {
                LoaderType.Forge => await FetchForgeDetailedVersionsAsync(trimmedMc, listSource, forceRefresh, policy, cts.Token).ConfigureAwait(false),
                LoaderType.NeoForge => await FetchNeoForgeDetailedVersionsAsync(trimmedMc, preferOfficial, cts.Token).ConfigureAwait(false),
                LoaderType.Fabric => await ReadVersionUrlsAsync(
                    [$"https://meta.fabricmc.net/v2/versions/loader/{Uri.EscapeDataString(NormalizeFabricTargetMcVersion(trimmedMc))}",
                     $"https://bmclapi2.bangbang93.com/fabric-meta/v2/versions/loader/{Uri.EscapeDataString(NormalizeFabricTargetMcVersion(trimmedMc))}"],
                    static (_, text) => ParseFabricVersions(text), cts.Token).ConfigureAwait(false),
                LoaderType.LegacyFabric => await ReadVersionUrlsAsync(
                    [$"https://meta.legacyfabric.net/v2/versions/loader/{Uri.EscapeDataString(trimmedMc)}"],
                    static (_, text) => ParseFabricVersions(text), cts.Token).ConfigureAwait(false),
                LoaderType.Quilt => await ReadVersionUrlsAsync(
                    [$"https://meta.quiltmc.org/v3/versions/loader/{Uri.EscapeDataString(trimmedMc)}"],
                    static (_, text) => ParseFabricVersions(text), cts.Token).ConfigureAwait(false),
                LoaderType.OptiFine => await FetchOptiFineDetailedVersionsAsync(trimmedMc, listSource, forceRefresh, cts.Token).ConfigureAwait(false),
                LoaderType.Cleanroom when string.Equals(trimmedMc, "1.12.2", StringComparison.OrdinalIgnoreCase) =>
                    await FetchCleanroomDetailedVersionsAsync(cts.Token).ConfigureAwait(false),
                LoaderType.LabyMod => await FetchLabyModVersionsAsync(trimmedMc, forceRefresh, cts.Token).ConfigureAwait(false),
                LoaderType.LiteLoader => await FetchLiteLoaderDetailedVersionsAsync(trimmedMc, preferOfficial, cts.Token).ConfigureAwait(false),
                _ => ImmutableArray<LoaderVersionOption>.Empty
            };

            if (!items.IsEmpty)
                _loaderVersionsCache[cacheKey] = (DateTimeOffset.UtcNow, items);
            return items;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException ex) { throw new IOException($"获取 {type} 版本列表超时。", ex); }
        catch (JsonException ex) { throw new InvalidDataException($"{type} 版本列表格式无效。", ex); }
    }

    private async Task<bool> PreferOfficialMirrorAsync(CancellationToken ct, bool catalogue = false)
    {
        var policy = (await _settings.GetAsync(ct).ConfigureAwait(false)).Download;
        return DownloadNetworkPolicy.GameMode(policy, catalogue) is 2 or 3;
    }

    private async Task<string?> FetchHedgedStringAsync(
        IReadOnlyList<string> urls,
        CancellationToken ct,
        Func<string, bool>? validator = null,
        bool catalogue = true)
    {
        var settings = (await _settings.GetAsync(ct).ConfigureAwait(false)).Download;
        urls = DownloadNetworkPolicy.GameUrls(urls, settings, DownloadNetworkPolicy.GameMode(settings, catalogue));
        if (urls.Count == 0) return null;
        if (urls.Count == 1) return await TryGetSingleStringAsync(urls[0], validator, ct).ConfigureAwait(false);

        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var primaryTask = TryGetSingleStringAsync(urls[0], validator, raceCts.Token);
        var hedgeDelay = Task.Delay(TimeSpan.FromMilliseconds(950), raceCts.Token);
        var first = await Task.WhenAny(primaryTask, hedgeDelay).ConfigureAwait(false);
        if (first == primaryTask)
        {
            var res = await primaryTask.ConfigureAwait(false);
            if (res is not null)
            {
                raceCts.Cancel();
                return res;
            }
        }

        var pending = new List<Task<string?>>(urls.Count);
        if (first != primaryTask) pending.Add(primaryTask);
        for (var i = 1; i < urls.Count; i++)
            pending.Add(TryGetSingleStringAsync(urls[i], validator, raceCts.Token));

        while (pending.Count > 0)
        {
            var done = await Task.WhenAny(pending).ConfigureAwait(false);
            pending.Remove(done);
            var candidate = await done.ConfigureAwait(false);
            if (candidate is not null)
            {
                raceCts.Cancel();
                return candidate;
            }
        }

        return null;
    }

    private async Task<string?> TryGetSingleStringAsync(string url, Func<string, bool>? validator, CancellationToken ct, bool reportFailure = false)
    {
        try
        {
            var policy = (await _settings.GetAsync(ct).ConfigureAwait(false)).Download;
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            DownloadNetworkPolicy.ApplyHttpVersion(req, policy.HttpMode, smallOrBatch: true);
            req.Headers.UserAgent.ParseAdd(LauncherRelease.UserAgent);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(DownloadNetworkPolicy.IsMirror(req.RequestUri!) ? 6 : 11));
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
            resp.EnsureSuccessStatusCode();
            var text = await resp.Content.ReadAsStringAsync(budget.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text) || validator is not null && !validator(text))
                throw new InvalidDataException("版本源返回了无效内容。");
            if (text.AsSpan().TrimStart() is [('{' or '['), ..])
            {
                using var validJson = JsonDocument.Parse(text);
            }
            return text;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) when (!reportFailure) { return null; }
    }

    private static ImmutableArray<LoaderVersionOption> ParseFabricVersions(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("加载器版本列表格式无效。");
        var list = new List<LoaderVersionOption>();
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            if (!el.TryGetProperty("loader", out var loaderNode)) continue;
            var ver = loaderNode.TryGetProperty("version", out var vEl) ? vEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(ver)) continue;

            var stable = loaderNode.TryGetProperty("stable", out var stEl)
                ? stEl.ValueKind == JsonValueKind.True
                : !ver.Contains("beta", StringComparison.OrdinalIgnoreCase) && !ver.Contains("alpha", StringComparison.OrdinalIgnoreCase);

            var cleanDisplay = ver.Replace("+build", "", StringComparison.OrdinalIgnoreCase);
            list.Add(new LoaderVersionOption(ver, cleanDisplay, IsStable: stable, ChannelBadge: stable ? "稳定" : "测试版"));
        }

        // Some catalogues return database order. Prefer the latest stable loader, even if previews came first.
        if (list.Count == 0 && doc.RootElement.GetArrayLength() > 0)
            throw new InvalidDataException("版本清单缺少加载器信息。");
        var sorted = list.DistinctBy(x => x.Version, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(x => x.IsStable)
            .ThenByDescending(x => x.Version, Comparer<string>.Create(MinecraftVersionHelper.CompareLooseVersion))
            .ToArray();
        if (sorted.Length > 0) sorted[0] = sorted[0] with { IsRecommended = true, ChannelBadge = "推荐" };
        return sorted.ToImmutableArray();
    }

    private async Task<ImmutableArray<LoaderVersionOption>> ReadMirrorForgeVersionsAsync(
        string mcVersion,
        bool preferOfficial,
        bool forceRefresh,
        CancellationToken ct)
    {
        var bmclUrl = $"https://bmclapi2.bangbang93.com/forge/minecraft/{Uri.EscapeDataString(mcVersion.Replace('-', '_'))}";
        var json = await TryGetSingleStringAsync(bmclUrl, static s => s.TrimStart().StartsWith('['), ct, reportFailure: true).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json)) return [];

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];

        var rawItems = doc.RootElement.EnumerateArray().ToArray();
        if (rawItems.Length == 0) return [];

        string? promoRecommended = null;
        if (rawItems.Length > 1)
            promoRecommended = await TryGetForgeRecommendedVersionAsync(mcVersion, preferOfficial, forceRefresh, ct).ConfigureAwait(false);

        var parsed = new List<LoaderVersionOption>(rawItems.Length);
        foreach (var el in rawItems)
        {
            var ver = el.TryGetProperty("version", out var vEl) ? vEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(ver) || !ValidBranch(ver)) continue;
            string? installerHash = null;
            // Auto-install requires a runnable installer, not a legacy universal archive.
            if (el.TryGetProperty("files", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array && filesEl.GetArrayLength() > 0)
            {
                var hasInstaller = false;
                foreach (var f in filesEl.EnumerateArray())
                {
                    var cat = f.TryGetProperty("category", out var cEl) ? cEl.GetString() : null;
                    var fmt = f.TryGetProperty("format", out var fEl) ? fEl.GetString() : null;
                    if (string.Equals(cat, "installer", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(fmt, "jar", StringComparison.OrdinalIgnoreCase))
                    {
                        hasInstaller = true;
                        if (f.TryGetProperty("sha1", out var hash) || f.TryGetProperty("hash", out hash))
                            installerHash = hash.ToString();
                        break;
                    }
                }
                if (!hasInstaller) continue;
            }

            var branch = el.TryGetProperty("branch", out var bEl) && bEl.ValueKind == JsonValueKind.String
                ? bEl.GetString()
                : null;
            string? dateStr = null;
            if (el.TryGetProperty("modified", out var mEl) && DateTimeOffset.TryParse(mEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
                dateStr = dt.ToLocalTime().ToString("yyyy-MM-dd");

            var isPromoRec = !string.IsNullOrWhiteSpace(promoRecommended)
                && string.Equals(ver, promoRecommended, StringComparison.OrdinalIgnoreCase);

            parsed.Add(ForgeOption(mcVersion, ver, branch ?? ResolveLegacyForgeBranch(mcVersion, ver), dateStr, isPromoRec, installerHash));
        }

        return SortForgeVersions(parsed);
    }

    private async Task<string?> TryGetForgeRecommendedVersionAsync(string mcVersion, bool preferOfficial, bool forceRefresh, CancellationToken ct)
    {
        try
        {
            Dictionary<string, string>? promos = null;
            if (!forceRefresh && _forgePromosCache is { } cached && DateTimeOffset.UtcNow - cached.CachedAt < TimeSpan.FromMinutes(30))
            {
                promos = cached.Promos;
            }
            else
            {
                using var promoCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                promoCts.CancelAfter(TimeSpan.FromMilliseconds(1800));
                var urls = preferOfficial
                    ? new[] { "https://files.minecraftforge.net/net/minecraftforge/forge/promotions_slim.json", "https://bmclapi2.bangbang93.com/forge/promos" }
                    : new[] { "https://bmclapi2.bangbang93.com/forge/promos", "https://files.minecraftforge.net/net/minecraftforge/forge/promotions_slim.json" };
                var json = await FetchHedgedStringAsync(urls, promoCts.Token, static s => s.Contains("promos", StringComparison.OrdinalIgnoreCase)).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(json))
                {
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("promos", out var pNode) && pNode.ValueKind == JsonValueKind.Object)
                    {
                        promos = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var prop in pNode.EnumerateObject())
                        {
                            if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { Length: > 0 } val)
                                promos[prop.Name] = val;
                        }
                        _forgePromosCache = (DateTimeOffset.UtcNow, promos);
                    }
                }
            }

            if (promos is not null && promos.TryGetValue($"{mcVersion}-recommended", out var rec))
                return rec;
        }
        catch { }
        return null;
    }

    private async Task<ImmutableArray<LoaderVersionOption>> FetchNeoForgeDetailedVersionsAsync(
        string mcVersion,
        bool preferOfficial,
        CancellationToken ct)
    {
        var isLegacy1201 = string.Equals(mcVersion, "1.20.1", StringComparison.OrdinalIgnoreCase);

        // Race BMCLAPI per-MC list endpoint + Maven metadata with 950ms hedge (supports 1.20.1, 1.20.2..1.21.x, and 26.x!)
        var bmclListUrl = $"https://bmclapi2.bangbang93.com/neoforge/list/{Uri.EscapeDataString(mcVersion)}";
        var mavenOfficialUrl = isLegacy1201
            ? "https://maven.neoforged.net/api/maven/versions/releases/net/neoforged/forge"
            : "https://maven.neoforged.net/api/maven/versions/releases/net/neoforged/neoforge";
        var mavenBmclUrl = isLegacy1201
            ? "https://bmclapi2.bangbang93.com/neoforge/meta/api/maven/details/releases/net/neoforged/forge"
            : "https://bmclapi2.bangbang93.com/neoforge/meta/api/maven/details/releases/net/neoforged/neoforge";

        var urls = preferOfficial
            ? new[] { mavenOfficialUrl, bmclListUrl, mavenBmclUrl }
            : new[] { bmclListUrl, mavenBmclUrl, mavenOfficialUrl };

        return await ReadVersionUrlsAsync(urls, (url, json) =>
        {
            var rawVersions = new List<string>();
            ExtractNeoForgeVersionsFromJson(json, mcVersion, filterByMc: url != bmclListUrl, rawVersions);
            if (url == bmclListUrl)
                rawVersions.RemoveAll(v => !(isLegacy1201 && v.StartsWith("47.", StringComparison.Ordinal)) &&
                    !MinecraftVersionHelper.DoesNeoForgeVersionMatchMinecraft(v, mcVersion));
            return FormatNeoForgeVersions(rawVersions);
        }, ct).ConfigureAwait(false);
    }

    private static ImmutableArray<LoaderVersionOption> FormatNeoForgeVersions(List<string> rawVersions)
    {
        if (rawVersions.Count == 0) return [];

        var distinct = rawVersions
            .Where(v => !string.Equals(v, "47.1.82", StringComparison.OrdinalIgnoreCase)
                     && !string.Equals(v, "1.20.1-47.1.82", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(
                v => v.StartsWith("1.20.1-", StringComparison.OrdinalIgnoreCase) ? v["1.20.1-".Length..] : v,
                Comparer<string>.Create(MinecraftVersionHelper.CompareLooseVersion))
            .ToList();

        var result = new List<LoaderVersionOption>(distinct.Count);
        var recAssigned = false;
        foreach (var raw in distinct)
        {
            var isBeta = raw.Contains("beta", StringComparison.OrdinalIgnoreCase)
                      || raw.Contains("alpha", StringComparison.OrdinalIgnoreCase);
            var display = raw.StartsWith("1.20.1-", StringComparison.OrdinalIgnoreCase)
                ? raw["1.20.1-".Length..]
                : raw;
            var isRec = !recAssigned && !isBeta;
            if (isRec) recAssigned = true;
            var badge = isRec ? "推荐" : (!isBeta ? "稳定" : "测试版");

            result.Add(new LoaderVersionOption(
                raw,
                display,
                IsStable: !isBeta,
                IsRecommended: isRec,
                ChannelBadge: badge));
        }

        if (!recAssigned && result.Count > 0)
            result[0] = result[0] with { IsRecommended = true, ChannelBadge = "最新测试" };

        return result.ToImmutableArray();
    }

    private static void ExtractNeoForgeVersionsFromJson(string json, string mcVersion, bool filterByMc, List<string> target)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in root.EnumerateArray())
            {
                var v = item.ValueKind == JsonValueKind.String
                    ? item.GetString()
                    : (item.TryGetProperty("version", out var vEl) ? vEl.GetString()
                       : item.TryGetProperty("rawVersion", out var rvEl) ? rvEl.GetString() : null);
                if (string.IsNullOrWhiteSpace(v)) continue;
                if (!filterByMc || MinecraftVersionHelper.DoesNeoForgeVersionMatchMinecraft(v, mcVersion))
                    target.Add(v);
            }
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("versions", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    var v = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(v) && (!filterByMc || MinecraftVersionHelper.DoesNeoForgeVersionMatchMinecraft(v, mcVersion)))
                        target.Add(v);
                }
            }
            else if (root.TryGetProperty("files", out var filesArr) && filesArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in filesArr.EnumerateArray())
                {
                    var name = item.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(name)
                        && !name.Contains("maven-metadata", StringComparison.OrdinalIgnoreCase)
                        && (!filterByMc || MinecraftVersionHelper.DoesNeoForgeVersionMatchMinecraft(name, mcVersion)))
                        target.Add(name);
                }
            }
            else throw new InvalidDataException("NeoForge 版本列表格式无效。");
        }
        else throw new InvalidDataException("NeoForge 版本列表格式无效。");
    }

    private Task<ImmutableArray<LoaderVersionOption>> FetchOptiFineDetailedVersionsAsync(
        string mcVersion, int mode, bool refresh, CancellationToken ct) => ReadCatalogueAsync(mode, async token =>
        {
            var html = await TryGetSingleStringAsync("https://optifine.net/downloads",
                static text => text.Contains("OptiFine_", StringComparison.Ordinal), token, reportFailure: true).ConfigureAwait(false);
            return html is null ? [] : ParseOfficialOptiFineVersions(html, mcVersion);
        }, token => ReadMirrorOptiFineVersionsAsync(mcVersion, refresh, token), ct);

    private async Task<ImmutableArray<LoaderVersionOption>> ReadMirrorOptiFineVersionsAsync(
        string mcVersion,
        bool forceRefresh,
        CancellationToken ct)
    {
        string? rawJson = null;
        if (!forceRefresh && _optifineCatalogCache is { } cached && DateTimeOffset.UtcNow - cached.CachedAt < TimeSpan.FromMinutes(20))
        {
            rawJson = cached.RawJson;
        }
        else
        {
            rawJson = await TryGetSingleStringAsync(
                "https://bmclapi2.bangbang93.com/optifine/versionList",
                static s => s.TrimStart().StartsWith('['),
                ct, reportFailure: true).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(rawJson))
                _optifineCatalogCache = (DateTimeOffset.UtcNow, rawJson);
        }

        var entries = new List<LoaderVersionOption>();
        if (!string.IsNullOrWhiteSpace(rawJson))
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    var mc = item.TryGetProperty("mcversion", out var mcEl) ? mcEl.GetString() ?? "" : "";
                    if (mc.EndsWith(".0", StringComparison.Ordinal) && mc.Count(c => c == '.') == 2)
                        mc = mc[..^2];
                    if (!string.Equals(mc, mcVersion, StringComparison.OrdinalIgnoreCase)) continue;

                    var kind = item.TryGetProperty("type", out var kindEl) ? kindEl.GetString() : null;
                    var patch = item.TryGetProperty("patch", out var patchEl) ? patchEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(patch)) continue;

                    var hasForgeProp = item.TryGetProperty("forge", out var forgeEl);
                    string? reqForge = null;
                    if (hasForgeProp && forgeEl.ValueKind == JsonValueKind.String)
                    {
                        var rawForge = (forgeEl.GetString() ?? "").Replace("Forge ", "", StringComparison.OrdinalIgnoreCase).Replace("#", "").Trim();
                        reqForge = rawForge.Contains("N/A", StringComparison.OrdinalIgnoreCase) ? null : rawForge;
                    }

                    var isPreview = patch.Contains("pre", StringComparison.OrdinalIgnoreCase);
                    var display = $"{kind.Replace('_', ' ')} {patch}".Trim();
                    entries.Add(new LoaderVersionOption(
                        $"{kind}/{patch}",
                        display,
                        IsStable: !isPreview,
                        IsRecommended: false,
                        ChannelBadge: isPreview ? "预览版" : "正式版",
                        RequiredForgeVersion: reqForge,
                        HasForgeMetadata: hasForgeProp));
                }
            }
        }

        return SortOptiFineVersions(entries);
    }

    internal static ImmutableArray<LoaderVersionOption> ParseOfficialOptiFineVersions(string html, string mcVersion)
    {
        var entries = new List<LoaderVersionOption>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var timeout = TimeSpan.FromSeconds(2);
        foreach (Match file in Regex.Matches(html, @"OptiFine_(?<mc>[0-9.]+)_(?<type>HD_[A-Z])_(?<patch>[A-Za-z0-9_]+)\.jar", RegexOptions.CultureInvariant, timeout))
        {
            var mc = file.Groups["mc"].Value;
            if (mc.EndsWith(".0", StringComparison.Ordinal) && mc.Count(c => c == '.') == 2) mc = mc[..^2];
            if (!mc.Equals(mcVersion, StringComparison.OrdinalIgnoreCase) || !seen.Add(file.Value)) continue;
            var kind = file.Groups["type"].Value;
            var patch = file.Groups["patch"].Value;
            var end = html.IndexOf("</tr>", file.Index, StringComparison.OrdinalIgnoreCase);
            var row = end < 0 || end - file.Index > 8192 ? "" : html[file.Index..end];
            var forge = Regex.Match(row, """class=['"]colForge['"][^>]*>\s*([^<]*)""", RegexOptions.IgnoreCase, timeout);
            var raw = WebUtility.HtmlDecode(forge.Groups[1].Value).Replace("Forge", "", StringComparison.OrdinalIgnoreCase)
                .Replace("#", "").Trim();
            string? required = !forge.Success || raw.Contains("N/A", StringComparison.OrdinalIgnoreCase) ? null : raw;
            var date = Regex.Match(row, """class=['"]colDate['"][^>]*>\s*([0-9.]+)""", RegexOptions.IgnoreCase, timeout);
            var release = DateTime.TryParseExact(date.Groups[1].Value, "dd.MM.yyyy", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed) ? parsed.ToString("yyyy-MM-dd") : null;
            var preview = patch.Contains("pre", StringComparison.OrdinalIgnoreCase);
            entries.Add(new LoaderVersionOption($"{kind}/{patch}", $"{kind.Replace('_', ' ')} {patch}",
                IsStable: !preview, ChannelBadge: preview ? "预览版" : "正式版", ReleaseDate: release,
                RequiredForgeVersion: required, HasForgeMetadata: forge.Success));
        }
        return SortOptiFineVersions(entries);
    }

    private static ImmutableArray<LoaderVersionOption> SortOptiFineVersions(List<LoaderVersionOption> entries)
    {
        var sorted = entries
            .DistinctBy(x => x.Version, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(x => x.IsStable)
            .ThenByDescending(x => x.DisplayVersion, Comparer<string>.Create(MinecraftVersionHelper.CompareLooseVersion))
            .ToList();

        if (sorted.Count > 0)
            sorted[0] = sorted[0] with { IsRecommended = true, ChannelBadge = sorted[0].IsStable ? "推荐" : "最新预览" };

        return sorted.ToImmutableArray();
    }

    private async Task<ImmutableArray<LoaderVersionOption>> FetchCleanroomDetailedVersionsAsync(CancellationToken ct)
    {
        const string releases = "https://api.github.com/repos/CleanroomMC/Cleanroom/releases";
        const string feed = "https://github.com/CleanroomMC/Cleanroom/releases.atom";
        var list = new List<LoaderVersionOption>();

        void Add(string? tag, bool prerelease, string? date)
        {
            if (string.IsNullOrWhiteSpace(tag) || !Regex.IsMatch(tag, @"^[0-9][A-Za-z0-9._+-]{0,80}$")) return;
            var isPre = prerelease || tag.Contains("alpha", StringComparison.OrdinalIgnoreCase)
                || tag.Contains("beta", StringComparison.OrdinalIgnoreCase);
            var dateStr = DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt) ? dt.ToLocalTime().ToString("yyyy-MM-dd") : null;
            list.Add(new LoaderVersionOption(tag, tag, IsStable: !isPre, IsRecommended: false,
                ChannelBadge: isPre ? "测试版" : "稳定", ReleaseDate: dateStr));
        }

        using var primary = CancellationTokenSource.CreateLinkedTokenSource(ct);
        primary.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            var json = await TryGetSingleStringAsync(releases, static s => s.TrimStart().StartsWith('['), primary.Token).ConfigureAwait(false);
            if (json is not null)
            {
                using var doc = JsonDocument.Parse(json);
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty("tag_name", out var t)
                        || t.ValueKind != JsonValueKind.String || (el.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True)) continue;
                    Add(t.GetString(), el.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True,
                        el.TryGetProperty("published_at", out var date) ? date.ToString() : null);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (JsonException) { }

        // The official Atom feed remains available when anonymous API quota runs out.
        if (list.Count == 0)
        {
            var xml = await TryGetSingleStringAsync(feed, static s => s.Contains("<feed", StringComparison.Ordinal), ct).ConfigureAwait(false);
            if (xml is null) throw new IOException("无法获取 Cleanroom 版本列表。");
            System.Xml.Linq.XNamespace atom = "http://www.w3.org/2005/Atom";
            var entries = System.Xml.Linq.XDocument.Parse(xml).Root?.Elements(atom + "entry") ?? [];
            const string prefix = "https://github.com/CleanroomMC/Cleanroom/releases/tag/";
            foreach (var entry in entries)
                foreach (var link in entry.Elements(atom + "link"))
                {
                    var href = (string?)link.Attribute("href");
                    if (href?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true)
                        Add(href[prefix.Length..], false, (string?)entry.Element(atom + "updated"));
                }
        }

        list = list
            .DistinctBy(x => x.Version, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(x => x.Version, Comparer<string>.Create(MinecraftVersionHelper.CompareLooseVersion))
            .ToList();
        if (list.Count > 0)
            list[0] = list[0] with { IsRecommended = true, ChannelBadge = "推荐" };

        return list.ToImmutableArray();
    }

    private async Task<ImmutableArray<LoaderVersionOption>> FetchLiteLoaderDetailedVersionsAsync(
        string mcVersion,
        bool preferOfficial,
        CancellationToken ct)
    {
        var metadata = await ResolveLiteLoaderMetadataAsync(mcVersion, ct, preferOfficial).ConfigureAwait(false);
        if (metadata is null) return [];
        var isSnapshot = metadata.Version.Contains("SNAPSHOT", StringComparison.OrdinalIgnoreCase);
        return
        [
            new LoaderVersionOption(
                metadata.Version,
                metadata.Version,
                IsStable: !isSnapshot,
                IsRecommended: true,
                ChannelBadge: isSnapshot ? "快照版" : "推荐",
                ReleaseDate: metadata.ReleaseDate)
        ];
    }

    private async Task<string> ResolveLatestLoaderVersionAsync(LoaderType type, string mcVersion, string fallback, CancellationToken ct)
    {
        try
        {
            // The catalogue already owns its timeout. A shorter nested deadline
            // made automatic installs fail on high-latency connections.
            var list = await GetDetailedLoaderVersionsAsync(type, mcVersion, forceRefresh: false, ct).ConfigureAwait(false);
            var best = list.FirstOrDefault(x => x.IsRecommended)
                ?? list.FirstOrDefault(x => x.IsStable)
                ?? list.FirstOrDefault();
            if (best is not null && !string.IsNullOrWhiteSpace(best.Version))
                return best.Version;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch { }

        return fallback;
    }

    private async Task<LiteLoaderMetadata?> ResolveLiteLoaderMetadataAsync(string mcVersion, CancellationToken ct, bool preferOfficial = false)
    {
        string? rawJson = null;
        var mode = DownloadNetworkPolicy.GameMode((await _settings.GetAsync(ct).ConfigureAwait(false)).Download, catalogue: true);
        if (_liteLoaderCatalogCache is { } cached && cached.Mode == mode && DateTimeOffset.UtcNow - cached.CachedAt < TimeSpan.FromMinutes(20))
        {
            rawJson = cached.RawJson;
        }
        else
        {
            var endpoints = preferOfficial
                ? new[]
                  {
                      "https://dl.liteloader.com/versions/versions.json",
                      "https://bmclapi2.bangbang93.com/maven/com/mumfrey/liteloader/versions.json"
                  }
                : new[]
                  {
                      "https://bmclapi2.bangbang93.com/maven/com/mumfrey/liteloader/versions.json",
                      "https://dl.liteloader.com/versions/versions.json"
                  };
            rawJson = await FetchHedgedStringAsync(endpoints, ct, static s => s.Contains("\"versions\"", StringComparison.OrdinalIgnoreCase)).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(rawJson))
                _liteLoaderCatalogCache = (DateTimeOffset.UtcNow, mode, rawJson);
        }

        if (string.IsNullOrWhiteSpace(rawJson)) throw new IOException("无法获取 LiteLoader 版本列表。");
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (!doc.RootElement.TryGetProperty("versions", out var versions)
                || !versions.TryGetProperty(mcVersion, out var versionNode)) return null;

            var streamNode = versionNode.TryGetProperty("artefacts", out var artifacts)
                ? artifacts
                : versionNode.TryGetProperty("snapshots", out var snapshots) ? snapshots : default;
            if (streamNode.ValueKind != JsonValueKind.Object
                || !streamNode.TryGetProperty("com.mumfrey:liteloader", out var liteNode)) return null;
            if (!liteNode.TryGetProperty("latest", out var latest)) return null;

            var version = latest.TryGetProperty("version", out var ve) ? ve.GetString() : null;
            var file = latest.TryGetProperty("file", out var fe) ? fe.GetString() : null;
            var tweak = latest.TryGetProperty("tweakClass", out var te) ? te.GetString() : null;
            if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(file) || string.IsNullOrWhiteSpace(tweak)) return null;

            string? releaseDate = null;
            if (latest.TryGetProperty("timestamp", out var tsEl))
            {
                var tsStr = tsEl.ValueKind == JsonValueKind.String ? tsEl.GetString() : tsEl.ToString();
                if (long.TryParse(tsStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixSec) && unixSec > 0)
                    releaseDate = DateTimeOffset.FromUnixTimeSeconds(unixSec).ToLocalTime().ToString("yyyy-MM-dd");
            }

            var libs = new List<(string Name, string? Url)>();
            if (latest.TryGetProperty("libraries", out var libArray) && libArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var lib in libArray.EnumerateArray())
                {
                    var name = lib.TryGetProperty("name", out var ne) ? ne.GetString() : null;
                    var url = lib.TryGetProperty("url", out var ue) ? ue.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(name)) libs.Add((name!, url));
                }
            }
            libs.Add(("com.mumfrey:liteloader:" + version, "https://dl.liteloader.com/versions/"));
            return new LiteLoaderMetadata(version!, file!, tweak!, libs.ToImmutableArray(), releaseDate);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    private async Task InstallLiteLoaderAsync(string mcVersion, string loaderVersion, string mcRoot, CancellationToken ct)
    {
        var metadata = await ResolveLiteLoaderMetadataAsync(mcVersion, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"未找到 Minecraft {mcVersion} 对应的 LiteLoader 版本。");
        if (!string.Equals(metadata.Version, loaderVersion, StringComparison.OrdinalIgnoreCase))
            metadata = metadata with { Version = loaderVersion };

        var versionId = $"{mcVersion}-LiteLoader";
        var versionDir = Path.Combine(mcRoot, "versions", versionId);
        Directory.CreateDirectory(versionDir);
        var preferOfficial = await PreferOfficialMirrorAsync(ct).ConfigureAwait(false);
        foreach (var library in metadata.Libraries)
        {
            var isLiteLoaderJar = library.Name.StartsWith("com.mumfrey:liteloader:", StringComparison.OrdinalIgnoreCase);
            await DownloadMavenLibraryAsync(library.Name, library.Url, mcRoot, ct, preferOfficial, isLiteLoaderJar ? metadata.FileName : null).ConfigureAwait(false);
        }

        // PCL 1:1: MC < 1.13 uses legacy minecraftArguments; 1.13+ uses arguments.game
        var isLegacyArgs = !MinecraftVersionHelper.IsAtLeast(mcVersion, "1.13");
        var vanillaLegacyArgs = isLegacyArgs ? TryReadVanillaMinecraftArguments(mcRoot, mcVersion) : null;
        object json = isLegacyArgs
            ? new
            {
                id = versionId,
                time = DateTimeOffset.UtcNow,
                releaseTime = DateTimeOffset.UtcNow,
                type = "release",
                inheritsFrom = mcVersion,
                jar = mcVersion,
                mainClass = "net.minecraft.launchwrapper.Launch",
                minimumLauncherVersion = 18,
                minecraftArguments = string.IsNullOrWhiteSpace(vanillaLegacyArgs)
                    ? $"--username ${{auth_player_name}} --version ${{version_name}} --gameDir ${{game_directory}} --assetsDir ${{assets_root}} --assetIndex ${{assets_index_name}} --uuid ${{auth_uuid}} --accessToken ${{auth_access_token}} --userType ${{user_type}} --versionType ${{version_type}} --tweakClass {metadata.TweakClass}"
                    : $"{vanillaLegacyArgs} --tweakClass {metadata.TweakClass}",
                libraries = metadata.Libraries.Select(x => new { name = x.Name, url = x.Url }).ToArray()
            }
            : new
            {
                id = versionId,
                time = DateTimeOffset.UtcNow,
                releaseTime = DateTimeOffset.UtcNow,
                type = "release",
                inheritsFrom = mcVersion,
                jar = mcVersion,
                mainClass = "net.minecraft.launchwrapper.Launch",
                minimumLauncherVersion = 18,
                arguments = new { game = new[] { "--tweakClass", metadata.TweakClass } },
                libraries = metadata.Libraries.Select(x => new { name = x.Name, url = x.Url }).ToArray()
            };
        var path = Path.Combine(versionDir, versionId + ".json");
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(json, new JsonSerializerOptions { WriteIndented = true }), ct).ConfigureAwait(false);
        File.Move(temp, path, true);
    }

    private static string? TryReadVanillaMinecraftArguments(string mcRoot, string mcVersion)
    {
        try
        {
            var p = Path.Combine(mcRoot, "versions", mcVersion, mcVersion + ".json");
            if (!File.Exists(p)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(p));
            return doc.RootElement.TryGetProperty("minecraftArguments", out var ma) ? ma.GetString() : null;
        }
        catch { return null; }
    }

    private async Task DownloadMavenLibraryAsync(
        string coordinate,
        string? repository,
        string mcRoot,
        CancellationToken ct,
        bool preferOfficial = false,
        string? explicitFileName = null)
    {
        var relative = BuildMavenRelativePath(coordinate);
        if (string.IsNullOrWhiteSpace(relative)) return;
        var target = Path.Combine(mcRoot, "libraries", relative.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(target)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);

        var candidateUrls = new List<string>();
        var mirrorUrl = "https://bmclapi2.bangbang93.com/maven/" + relative;
        if (!preferOfficial) candidateUrls.Add(mirrorUrl);
        if (!string.IsNullOrWhiteSpace(repository))
        {
            var repoBase = repository!.TrimEnd('/') + "/";
            candidateUrls.Add(repoBase + relative);
            if (!string.IsNullOrWhiteSpace(explicitFileName))
            {
                var dirPart = relative.Contains('/') ? relative[..(relative.LastIndexOf('/') + 1)] : "";
                candidateUrls.Add(repoBase + dirPart + explicitFileName);
            }
        }
        candidateUrls.Add("https://libraries.minecraft.net/" + relative);
        if (preferOfficial) candidateUrls.Add(mirrorUrl);

        var ok = await DownloadFileWithVerificationAsync(candidateUrls.Distinct(StringComparer.Ordinal).ToArray(), target, null, null, ct).ConfigureAwait(false);
        if (!ok) throw new IOException($"依赖库下载失败：{coordinate}");
    }

    internal static string? BuildMavenRelativePath(string coordinate)
    {
        if (string.IsNullOrWhiteSpace(coordinate)) return null;
        if (coordinate.IndexOfAny(['/', '\\']) >= 0) return null;
        var ext = "jar";
        var atIdx = coordinate.IndexOf('@');
        var core = coordinate;
        if (atIdx > 0)
        {
            ext = coordinate[(atIdx + 1)..].Trim();
            core = coordinate[..atIdx];
        }
        var parts = core.Split(':');
        if (parts.Length is < 3 or > 4 || parts.Take(3).Any(string.IsNullOrWhiteSpace)
            || parts[0].Split('.').Any(string.IsNullOrEmpty) || parts.Any(p => p is "." or "..")
            || string.IsNullOrEmpty(ext) || ext.Contains(':')) return null;
        var groupPath = parts[0].Replace('.', '/');
        var artifact = parts[1];
        var version = parts[2];
        var classifier = parts.Length >= 4 && !string.IsNullOrWhiteSpace(parts[3]) ? "-" + parts[3] : "";
        return $"{groupPath}/{artifact}/{version}/{artifact}-{version}{classifier}.{ext}";
    }

    private async Task TryWriteFabricProfileJsonAsync(string mcVersion, string loaderVersion, CancellationToken ct)
    {
        var cfg = await _settings.GetAsync(ct).ConfigureAwait(false);
        await InstallProfileLoaderAsync("fabric", mcVersion, loaderVersion, cfg.Download.DefaultMinecraftDirectory, ct).ConfigureAwait(false);
    }

    private async Task<string> FetchLoaderProfileAsync(string loader, string mcVersion, string loaderVersion, bool server, CancellationToken ct)
    {
        var preferOfficial = await PreferOfficialMirrorAsync(ct).ConfigureAwait(false);
        var normalizedMc = loader.Equals("fabric", StringComparison.OrdinalIgnoreCase)
            ? NormalizeFabricTargetMcVersion(mcVersion)
            : mcVersion;
        var escMc = Uri.EscapeDataString(normalizedMc);
        var escVer = Uri.EscapeDataString(loaderVersion);
        IReadOnlyList<string> urls = loader.ToLowerInvariant() switch
        {
            "quilt" => preferOfficial
                ? [$"https://meta.quiltmc.org/v3/versions/loader/{escMc}/{escVer}/profile/json",
                   $"https://bmclapi2.bangbang93.com/quilt-meta/v3/versions/loader/{escMc}/{escVer}/profile/json"]
                : [$"https://bmclapi2.bangbang93.com/quilt-meta/v3/versions/loader/{escMc}/{escVer}/profile/json",
                   $"https://meta.quiltmc.org/v3/versions/loader/{escMc}/{escVer}/profile/json"],
            "legacyfabric" =>
                [$"https://meta.legacyfabric.net/v2/versions/loader/{escMc}/{escVer}/profile/json"],
            _ => preferOfficial
                ? [$"https://meta.fabricmc.net/v2/versions/loader/{escMc}/{escVer}/profile/json",
                   $"https://bmclapi2.bangbang93.com/fabric-meta/v2/versions/loader/{escMc}/{escVer}/profile/json"]
                : [$"https://bmclapi2.bangbang93.com/fabric-meta/v2/versions/loader/{escMc}/{escVer}/profile/json",
                   $"https://meta.fabricmc.net/v2/versions/loader/{escMc}/{escVer}/profile/json"]
        };

        if (server) urls = urls.Select(url => url.Replace("/profile/json", "/server/json", StringComparison.Ordinal)).ToArray();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var profileJson = await FetchHedgedStringAsync(urls, timeout.Token, static s => s.TrimStart().StartsWith('{'), catalogue: false).ConfigureAwait(false)
            ?? throw new IOException($"无法获取 {loader} {loaderVersion} ({mcVersion}) 启动配置清单。");
        return await CompleteProfileLibrariesAsync(profileJson, ct).ConfigureAwait(false);
    }

    private async Task InstallProfileLoaderAsync(string loader, string mcVersion, string loaderVersion, string mcRoot, CancellationToken ct)
    {
        var profileJson = await FetchLoaderProfileAsync(loader, mcVersion, loaderVersion, false, ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(profileJson);
        var versionId = doc.RootElement.TryGetProperty("id", out var id) ? id.GetString() : null;
        if (string.IsNullOrWhiteSpace(versionId)) throw new InvalidDataException($"{loader} 安装器未返回有效版本清单。");
        VersionProfile.RequireName(versionId);
        var versionsDir = Path.Combine(mcRoot, "versions", versionId);
        Directory.CreateDirectory(versionsDir);
        await DownloadProfileLibrariesAsync(doc.RootElement, mcRoot, ct).ConfigureAwait(false);
        var profilePath = Path.Combine(versionsDir, versionId + ".json");
        var tempProfilePath = profilePath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(tempProfilePath, profileJson, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(tempProfilePath, profilePath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempProfilePath)) File.Delete(tempProfilePath); } catch { }
        }
    }

    private async Task InstallJarLoaderAsync(LoaderType type, string mcVersion, string loaderVersion, string mcRoot,
        IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "Nexo", "loaders");
        Directory.CreateDirectory(tempDir);
        var safeVersion = string.Concat(loaderVersion.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c is '/' or '\\' ? '_' : c));
        var installer = Path.Combine(tempDir, $"{type}-{mcVersion}-{safeVersion}-{Guid.NewGuid():N}-installer.jar");
        var settings = await _settings.GetAsync(ct).ConfigureAwait(false);
        var policy = settings.Download;
        var mode = DownloadNetworkPolicy.GameMode(policy);
        var preferOfficial = mode is 2 or 3;
        var urls = type == LoaderType.OptiFine
            ? await BuildOptiFineDownloadUrlsAsync(mcVersion, loaderVersion, preferOfficial, ct).ConfigureAwait(false)
            : BuildLoaderInstallerUrls(type, mcVersion, loaderVersion, preferOfficial).ToArray();
        var forge = type == LoaderType.Forge ? CachedForgeVersion(mcVersion, loaderVersion, policy) : null;
        if (forge?.DownloadUrl is { } exact)
            urls = [.. DownloadNetworkPolicy.ExpandFileUrls([exact], policy), .. urls];
        urls = DownloadNetworkPolicy.GameUrls(urls, policy, mode);
        var originHashes = new Dictionary<string, string?>(StringComparer.Ordinal);
        Exception? last = null;
        JavaRuntimeInfo? java = null;
        var resolvingJava = false;
        try
        {
            foreach (var url in urls)
            {
                try
                {
                    await InstallTransferScope.WaitAsync(ct).ConfigureAwait(false);
                    progress?.Report(new("下载安装器", 88, 100, $"正在准备 {type} {loaderVersion} 安装器…"));
                    var expected = forge?.DownloadSha1;
                    if (expected is null && type is LoaderType.Forge or LoaderType.NeoForge &&
                        InstallerOrigin(url, urls) is { } origin && !originHashes.TryGetValue(origin, out expected))
                        originHashes[origin] = expected = await InstallerDigestAsync(origin, policy, ct).ConfigureAwait(false);
                    var cached = await StageInstallerAsync(url, installer, expected, policy, ct).ConfigureAwait(false);
                    await InstallTransferScope.WaitAsync(ct).ConfigureAwait(false);
                    progress?.Report(new("准备依赖", 89, 100, cached
                        ? $"已复用 {type} 安装器，正在校验运行库…" : $"正在校验 {type} 运行库…"));

                    // PCL ForgelikeLegacy 1:1: legacy Forge (< 1.13) & Cleanroom with install_profile.json without processors
                    // MUST be extracted directly instead of invoking Swing GUI --installClient!
                    if (type is LoaderType.Forge or LoaderType.Cleanroom
                        && await TryExtractLegacyInstallProfileAsync(installer, type, mcVersion, loaderVersion, mcRoot, ct).ConfigureAwait(false))
                    {
                        return;
                    }

                    LauncherProfiles.Ensure(mcRoot);

                    await InstallTransferScope.WaitAsync(ct).ConfigureAwait(false);
                    resolvingJava = true;
                    java ??= await ResolveLoaderInstallerJavaAsync(type, mcVersion, loaderVersion, progress, ct).ConfigureAwait(false);
                    resolvingJava = false;
                    var mapped = type != LoaderType.OptiFine &&
                        await PrepareForgeLibrariesAsync(installer, mcVersion, mcRoot, type, java, progress, ct).ConfigureAwait(false);
                    await InstallTransferScope.WaitAsync(ct).ConfigureAwait(false);
                    progress?.Report(new("执行安装器", 94, 100, $"正在运行 {type} 安装器并生成启动配置…"));
                    if (type == LoaderType.OptiFine)
                        await RunOptiFineSilentInstallAsync(installer, mcVersion, loaderVersion, mcRoot, java, ct).ConfigureAwait(false);
                    else
                        await RunForgeInstallerAsync(installer, mcRoot, type, java, settings, mapped, progress, ct).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (!resolvingJava) { last = ex; }
            }
        }
        finally
        {
            try { if (File.Exists(installer)) File.Delete(installer); } catch { }
        }
        var reason = last switch
        {
            OperationCanceledException => "网络或安装器超时",
            HttpRequestException { StatusCode: { } code } => $"下载请求返回 HTTP {(int)code}",
            InvalidDataException or InvalidOperationException or IOException or TimeoutException => last.Message,
            _ => "无法获取有效的安装文件"
        };
        throw new InvalidOperationException($"{type} 安装失败，{reason}", last);
    }

    private static IEnumerable<string> BuildLoaderInstallerUrls(LoaderType type, string mcVersion, string loaderVersion, bool preferOfficial = false) => type switch
    {
        LoaderType.Forge => BuildForgeInstallerUrls(mcVersion, loaderVersion, preferOfficial),
        LoaderType.NeoForge => BuildNeoForgeInstallerUrls(mcVersion, loaderVersion, preferOfficial),
        LoaderType.Cleanroom =>
        [$"https://github.com/CleanroomMC/Cleanroom/releases/download/{loaderVersion}/cleanroom-{loaderVersion}-installer.jar"],
        LoaderType.OptiFine =>
        [BuildOptiFineUrl(mcVersion, loaderVersion)],
        _ => []
    };

    internal static IEnumerable<string> BuildForgeInstallerUrls(string mcVersion, string loaderVersion, bool preferOfficial = false)
    {
        var normMc = mcVersion.Replace('-', '_');
        var branch = ResolveLegacyForgeBranch(mcVersion, loaderVersion);
        var fullVer = string.IsNullOrEmpty(branch) ? $"{normMc}-{loaderVersion}" : $"{normMc}-{loaderVersion}-{branch}";
        var urls = new List<string>();
        var bmcl = $"https://bmclapi2.bangbang93.com/maven/net/minecraftforge/forge/{fullVer}/forge-{fullVer}-installer.jar";
        var official = $"https://maven.minecraftforge.net/net/minecraftforge/forge/{fullVer}/forge-{fullVer}-installer.jar";
        if (preferOfficial) { urls.Add(official); urls.Add(bmcl); }
        else { urls.Add(bmcl); urls.Add(official); }
        // Also try non-branched coordinate as fallback if a legacy branch heuristic was applied
        if (!string.IsNullOrEmpty(branch))
        {
            var plain = $"{normMc}-{loaderVersion}";
            urls.Add($"https://bmclapi2.bangbang93.com/maven/net/minecraftforge/forge/{plain}/forge-{plain}-installer.jar");
            urls.Add($"https://maven.minecraftforge.net/net/minecraftforge/forge/{plain}/forge-{plain}-installer.jar");
        }
        return urls;
    }

    private static string? ResolveLegacyForgeBranch(string mcVersion, string loaderVersion)
    {
        // PCL Forge.cs known legacy branch overrides
        if (loaderVersion is "11.15.1.2318" or "11.15.1.1902" or "11.15.1.1890")
            return "1.8.9";
        if (string.Equals(mcVersion, "1.7.10", StringComparison.OrdinalIgnoreCase))
        {
            var lastDot = loaderVersion.LastIndexOf('.');
            if (lastDot > 0 && int.TryParse(loaderVersion[(lastDot + 1)..], out var build) && build >= 1300)
                return "1.7.10";
        }
        return null;
    }

    private static IEnumerable<string> BuildNeoForgeInstallerUrls(string mcVersion, string loaderVersion, bool preferOfficial = false)
    {
        var isLegacy1201 = string.Equals(mcVersion, "1.20.1", StringComparison.OrdinalIgnoreCase)
            || loaderVersion.StartsWith("1.20.1-", StringComparison.OrdinalIgnoreCase)
            || loaderVersion.StartsWith("47.1.", StringComparison.OrdinalIgnoreCase);
        if (isLegacy1201)
        {
            var apiVer = loaderVersion.StartsWith("1.20.1-", StringComparison.OrdinalIgnoreCase)
                ? loaderVersion
                : $"1.20.1-{loaderVersion}";
            var bmcl = $"https://bmclapi2.bangbang93.com/maven/net/neoforged/forge/{apiVer}/forge-{apiVer}-installer.jar";
            var official = $"https://maven.neoforged.net/releases/net/neoforged/forge/{apiVer}/forge-{apiVer}-installer.jar";
            return preferOfficial ? [official, bmcl] : [bmcl, official];
        }

        var nfBmcl = $"https://bmclapi2.bangbang93.com/maven/net/neoforged/neoforge/{loaderVersion}/neoforge-{loaderVersion}-installer.jar";
        var nfOfficial = $"https://maven.neoforged.net/releases/net/neoforged/neoforge/{loaderVersion}/neoforge-{loaderVersion}-installer.jar";
        return preferOfficial ? [nfOfficial, nfBmcl] : [nfBmcl, nfOfficial];
    }

    internal static ImmutableArray<string> GetLoaderInstallerUrlsForTest(LoaderType type, string mcVersion, string loaderVersion) =>
        BuildLoaderInstallerUrls(type, mcVersion, loaderVersion).ToImmutableArray();

    private static string BuildOptiFineUrl(string mcVersion, string loaderVersion)
    {
        // PCL OptiFineLoader: BMCLAPI expects 1.8.0 / 1.9.0
        var bmclMc = mcVersion is "1.8" or "1.9" ? mcVersion + ".0" : mcVersion;
        var parts = loaderVersion.Split('/', 2, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2
            ? $"https://bmclapi2.bangbang93.com/optifine/{bmclMc}/{parts[0]}/{parts[1]}"
            : $"https://bmclapi2.bangbang93.com/optifine/{bmclMc}/HD_U/{Uri.EscapeDataString(loaderVersion)}";
    }

    private async Task<string[]> BuildOptiFineDownloadUrlsAsync(string mcVersion, string loaderVersion, bool preferOfficial, CancellationToken ct)
    {
        var bmclUrl = BuildOptiFineUrl(mcVersion, loaderVersion);
        var urls = new List<string>();
        if (!preferOfficial) urls.Add(bmclUrl);

        // PCL OptiFineLoader official fallback: scrape https://optifine.net/adloadx?f=<jarName> -> downloadx?f=...
        try
        {
            var cleanPatch = loaderVersion.Replace('/', '_').Replace('\\', '_').Replace(' ', '_');
            var isPre = cleanPatch.Contains("pre", StringComparison.OrdinalIgnoreCase);
            var jarName = $"{(isPre ? "preview_" : "")}OptiFine_{mcVersion}_{cleanPatch}.jar";
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://optifine.net/adloadx?f={Uri.EscapeDataString(jarName)}");
            var options = (await _settings.GetAsync(ct).ConfigureAwait(false)).Download;
            DownloadNetworkPolicy.ApplyHttpVersion(req, options.HttpMode, smallOrBatch: true);
            req.Headers.UserAgent.ParseAdd(LauncherRelease.UserAgent);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(6));
            using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var html = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                var m = Regex.Match(html, @"downloadx\?f=[^""'<>]+", RegexOptions.IgnoreCase);
                if (m.Success)
                    urls.Add("https://optifine.net/" + WebUtility.HtmlDecode(m.Value));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }

        if (preferOfficial) urls.Add(bmclUrl);
        return urls.Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// PCL ForgelikeLegacy 1:1 direct extraction for legacy Forge (&lt; 1.13) and Cleanroom installers
    /// without launching Swing GUI --installClient.
    /// </summary>
    internal async Task<bool> TryExtractLegacyInstallProfileAsync(
        string installerJarPath,
        LoaderType type,
        string mcVersion,
        string loaderVersion,
        string mcRoot,
        CancellationToken ct)
    {
        var isLegacyForge = type == LoaderType.Forge && !MinecraftVersionHelper.IsAtLeast(mcVersion, "1.13");
        if (!isLegacyForge && type != LoaderType.Cleanroom)
            return false;

        try
        {
            using var zip = ZipFile.OpenRead(installerJarPath);
            var profileEntry = zip.GetEntry("install_profile.json");
            if (profileEntry is null) return false;

            using var doc = await JsonDocument.ParseAsync(profileEntry.Open(), cancellationToken: ct).ConfigureAwait(false);
            var root = doc.RootElement;

            // Method 2: Legacy Forge (1.7.10 ~ 1.12.2) with "install" + "versionInfo"
            if (root.TryGetProperty("install", out var installObj) && installObj.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("versionInfo", out var versionInfo) && versionInfo.ValueKind == JsonValueKind.Object)
            {
                var targetId = installObj.TryGetProperty("target", out var tEl) ? tEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(targetId))
                    targetId = $"{mcVersion}-forge-{loaderVersion}";
                VersionProfile.RequireName(targetId);
                var filePathInZip = installObj.TryGetProperty("filePath", out var fpEl) ? fpEl.GetString() : null;
                var mavenCoord = installObj.TryGetProperty("path", out var pathEl) ? pathEl.GetString() : null;

                if (!string.IsNullOrWhiteSpace(filePathInZip) && !string.IsNullOrWhiteSpace(mavenCoord))
                {
                    var universalEntry = zip.GetEntry(filePathInZip!)
                        ?? zip.Entries.FirstOrDefault(e => e.Name.Equals(Path.GetFileName(filePathInZip), StringComparison.OrdinalIgnoreCase));
                    var relLib = BuildMavenRelativePath(mavenCoord!);
                    if (universalEntry is not null && !string.IsNullOrWhiteSpace(relLib))
                    {
                        var libTarget = Path.Combine(mcRoot, "libraries", relLib.Replace('/', Path.DirectorySeparatorChar));
                        Directory.CreateDirectory(Path.GetDirectoryName(libTarget)!);
                        await using var src = universalEntry.Open();
                        await using var dst = File.Create(libTarget);
                        await src.CopyToAsync(dst, ct).ConfigureAwait(false);
                    }
                }

                await DownloadProfileLibrariesAsync(versionInfo, mcRoot, ct, skipSelfArtifactPrefix: "net.minecraftforge:forge:").ConfigureAwait(false);

                var verNode = System.Text.Json.Nodes.JsonNode.Parse(versionInfo.GetRawText())?.AsObject()
                    ?? throw new InvalidDataException("无法解析旧版 Forge versionInfo。");
                verNode["id"] = targetId;
                verNode["inheritsFrom"] ??= mcVersion;
                verNode["jar"] ??= mcVersion;

                var verDir = Path.Combine(mcRoot, "versions", targetId!);
                Directory.CreateDirectory(verDir);
                var jsonPath = Path.Combine(verDir, targetId + ".json");
                await File.WriteAllTextAsync(jsonPath, verNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct).ConfigureAwait(false);
                return true;
            }

            // Method 1: Newer 1.12.2 Forge / Cleanroom without processors (has version.json + embedded maven/)
            var hasProcessors = root.TryGetProperty("processors", out var procs) && procs.ValueKind == JsonValueKind.Array && procs.GetArrayLength() > 0;
            if (!hasProcessors)
            {
                var jsonEntryName = root.TryGetProperty("json", out var jEl) ? jEl.GetString()?.TrimStart('/') : "version.json";
                var verEntry = zip.GetEntry(jsonEntryName ?? "version.json") ?? zip.GetEntry("version.json");
                if (verEntry is not null)
                {
                    // Unpack any embedded maven/ libraries inside the installer jar
                    foreach (var entry in zip.Entries)
                    {
                        if (!entry.FullName.StartsWith("maven/", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(entry.Name)) continue;
                        var rel = entry.FullName["maven/".Length..].Replace('/', Path.DirectorySeparatorChar);
                        var dest = ResolveLibraryFile(mcRoot, rel);
                        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                        await using var src = entry.Open();
                        await using var dst = File.Create(dest);
                        await src.CopyToAsync(dst, ct).ConfigureAwait(false);
                    }

                    var verText = await new StreamReader(verEntry.Open(), Encoding.UTF8).ReadToEndAsync(ct).ConfigureAwait(false);
                    using var verDoc = JsonDocument.Parse(verText);
                    var targetId = verDoc.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(targetId))
                        targetId = $"{mcVersion}-{type.ToString().ToLowerInvariant()}-{loaderVersion}";

                    VersionProfile.RequireName(targetId);
                    await DownloadProfileLibrariesAsync(verDoc.RootElement, mcRoot, ct).ConfigureAwait(false);
                    var verNode = System.Text.Json.Nodes.JsonNode.Parse(verText)?.AsObject();
                    if (verNode is not null)
                    {
                        StripConflictingLwjgl2Libraries(verNode);
                        var verDir = Path.Combine(mcRoot, "versions", targetId!);
                        Directory.CreateDirectory(verDir);
                        await File.WriteAllTextAsync(
                            Path.Combine(verDir, targetId + ".json"),
                            verNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                            ct).ConfigureAwait(false);
                        return true;
                    }
                }
            }
        }
        catch (JsonException ex) { throw new InvalidDataException($"无法读取 {type} 安装清单。", ex); }
        return false;
    }

    internal async Task<JavaRuntimeInfo> ResolveLoaderInstallerJavaAsync(LoaderType type, string mcVersion,
        string loaderVersion, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        var targetMajor = type switch
        {
            // The OptiFine patcher has a different minimum from the game it patches.
            LoaderType.OptiFine => MinecraftVersionHelper.IsAtLeast(mcVersion, "26.1.2", snapshotDefault: false) ? 21 : 8,
            LoaderType.Cleanroom => JavaManagerService.ResolveJavaVersionRange(mcVersion, [new(type, loaderVersion)]).MinMajor,
            _ => JavaManagerService.RequiredJavaMajor(mcVersion)
        };
        bool Compatible(JavaRuntimeInfo j) => j.IsEnabled && j.MajorVersion >= targetMajor && File.Exists(j.ExecutablePath) &&
            (j.MajorVersion != 8 || type == LoaderType.OptiFine || JavaLaunchRequirements.ParseJava8Update(j.Version) is >= 60);
        if (_java is null) return new JavaRuntimeInfo("java", "", targetMajor, "", "", false);

        // Concurrent installs share the completed runtime, but each task retains its own cancellation token.
        await _installerJavaGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            JavaRuntimeInfo? runtime = null;
            for (var attempt = 0; attempt < 2 && runtime is null; attempt++)
            {
                var pool = await _java.ScanAsync(attempt != 0, ct).ConfigureAwait(false);
                runtime = JavaManagerService.SelectBestJavaFromPool(pool.Where(Compatible), targetMajor, null);
            }
            if (runtime is null)
            {
                // The legacy Mojang Java 8 distribution can be older than 8u60.
                var needsUpdate = targetMajor == 8 && type != LoaderType.OptiFine;
                var major = _java.GetInstallOptions().Where(x => x.MajorVersion >= (needsUpdate ? 17 : targetMajor))
                    .Select(x => x.MajorVersion).Order().FirstOrDefault();
                var required = needsUpdate ? "8u60" : targetMajor.ToString();
                var reason = $"安装 {type} {loaderVersion}（Minecraft {mcVersion}）需要 Java {required} 或更高版本。";
                if (major == 0)
                    throw new InvalidOperationException(reason + "请在「设置 → Java 管理」中导入兼容的 Java。");
                var requirement = new JavaRuntimeRequiredException(reason, major, true);
                if (_confirmInstallerJava is null) throw requirement;
                progress?.Report(new("等待确认", 90, 100, $"等待确认下载 Java {major}…"));
                if (!await _confirmInstallerJava(requirement, ct).ConfigureAwait(false))
                    throw new JavaInstallDeclinedException();
                await InstallTransferScope.WaitAsync(ct).ConfigureAwait(false);
                runtime = await _java.InstallManagedAsync(major, progress is null ? null : new InstallerJavaProgress(progress), ct)
                    .ConfigureAwait(false);
                if (!Compatible(runtime))
                    throw new InvalidDataException("未找到已安装的 Java，请重新扫描。");
            }
            ct.ThrowIfCancellationRequested();
            var executable = runtime.ExecutablePath;
            if (executable.EndsWith("javaw.exe", StringComparison.OrdinalIgnoreCase))
            {
                var consoleJava = Path.Combine(Path.GetDirectoryName(executable)!, "java.exe");
                if (File.Exists(consoleJava)) executable = consoleJava;
            }
            return runtime with { ExecutablePath = executable };
        }
        finally { _installerJavaGate.Release(); }
    }

    internal sealed class InstallerJavaProgress(IProgress<OperationProgress> parent) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) =>
            parent.Report(new("准备 Java", 9000 + (long)(300 * (value.Ratio ?? 0)), 10000, value.Message ?? value.Stage));
    }

    /// <summary>
    /// PCL OptiFineLoader + OptiFineInstall 1:1:
    /// - MC &lt; 1.14: places OptiFine jar directly into libraries/optifine/OptiFine/... and writes legacy minecraftArguments JSON.
    /// - MC &gt;= 1.14: runs optifine.Installer inside an isolated temp .minecraft (preserving live launcher_profiles.json)
    ///   and falls back to clean-room optifine.Patcher if needed.
    /// </summary>
    private async Task RunOptiFineSilentInstallAsync(
        string installerJarPath,
        string mcVersion,
        string loaderVersion,
        string mcRoot,
        JavaRuntimeInfo java,
        CancellationToken ct)
    {
        var cleanPatch = loaderVersion.Replace('/', '_').Replace('\\', '_').Replace(' ', '_');
        var expectedVersionId = $"{mcVersion}-OptiFine_{cleanPatch}";
        var expectedJsonPath = Path.Combine(mcRoot, "versions", expectedVersionId, expectedVersionId + ".json");
        var optiVerCoord = $"{mcVersion}_{cleanPatch}";
        var optiLibDir = Path.Combine(mcRoot, "libraries", "optifine", "OptiFine", optiVerCoord);
        var patchedOptiJar = Path.Combine(optiLibDir, $"OptiFine-{optiVerCoord}.jar");
        var isPre114 = !MinecraftVersionHelper.IsAtLeast(mcVersion, "1.14");

        if (isPre114)
        {
            // PCL OptiFineLoader: MC < 1.14 skips Patcher/Installer; copy jar directly into libraries!
            Directory.CreateDirectory(optiLibDir);
            File.Copy(installerJarPath, patchedOptiJar, overwrite: true);
            await WriteOptiFineStandaloneProfileAsync(installerJarPath, mcVersion, optiVerCoord, expectedVersionId, expectedJsonPath, mcRoot, ct).ConfigureAwait(false);
            return;
        }

        // MC >= 1.14: invoke optifine.Installer in an isolated temp root so live launcher_profiles.json is never clobbered
        var home = Path.Combine(Path.GetTempPath(), "Nexo", "of-iso-" + Guid.NewGuid().ToString("N"));
        var isolatedRoot = Path.Combine(home, ".minecraft");
        try
        {
            var vanillaSrcDir = Path.Combine(mcRoot, "versions", mcVersion);
            var vanillaIsoDir = Path.Combine(isolatedRoot, "versions", mcVersion);
            Directory.CreateDirectory(vanillaIsoDir);
            LauncherProfiles.Ensure(isolatedRoot);
            foreach (var ext in new[] { ".json", ".jar" })
            {
                var src = Path.Combine(vanillaSrcDir, mcVersion + ext);
                if (File.Exists(src))
                    File.Copy(src, Path.Combine(vanillaIsoDir, mcVersion + ext), overwrite: true);
            }

            await RunOptiFineInstallerAsync(installerJarPath, isolatedRoot, java, ct).ConfigureAwait(false);

            // Copy produced versions/ and libraries/optifine/ back into real mcRoot
            var producedVerDir = Path.Combine(isolatedRoot, "versions", expectedVersionId);
            if (Directory.Exists(producedVerDir))
            {
                var realVerDir = Path.Combine(mcRoot, "versions", expectedVersionId);
                Directory.CreateDirectory(realVerDir);
                foreach (var f in Directory.EnumerateFiles(producedVerDir))
                    File.Copy(f, Path.Combine(realVerDir, Path.GetFileName(f)), overwrite: true);
            }
            var producedOptiLibs = Path.Combine(isolatedRoot, "libraries", "optifine");
            if (Directory.Exists(producedOptiLibs))
            {
                foreach (var f in Directory.EnumerateFiles(producedOptiLibs, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(Path.Combine(isolatedRoot, "libraries"), f);
                    var dest = ResolveLibraryFile(mcRoot, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.Copy(f, dest, overwrite: true);
                }
            }
            if (File.Exists(expectedJsonPath)) return;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }
        finally
        {
            try { if (Directory.Exists(home)) Directory.Delete(home, recursive: true); } catch { }
        }

        // Clean-room headless fallback using optifine.Patcher directly (zero Swing GUI!)
        var vanillaJar = Path.Combine(mcRoot, "versions", mcVersion, mcVersion + ".jar");
        if (!File.Exists(vanillaJar))
            throw new FileNotFoundException($"缺少原版客户端核心 JAR，无法静默修补 OptiFine：{vanillaJar}", vanillaJar);

        Directory.CreateDirectory(optiLibDir);
        var patchPsi = new ProcessStartInfo
        {
            FileName = java.ExecutablePath,
            WorkingDirectory = mcRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        patchPsi.ArgumentList.Add("-Djava.awt.headless=true");
        patchPsi.ArgumentList.Add("-cp");
        patchPsi.ArgumentList.Add(installerJarPath);
        patchPsi.ArgumentList.Add("optifine.Patcher");
        patchPsi.ArgumentList.Add(vanillaJar);
        patchPsi.ArgumentList.Add(installerJarPath);
        patchPsi.ArgumentList.Add(patchedOptiJar);

        await new LoaderInstallerProcess(LoaderType.OptiFine, null).RunAsync(patchPsi, false, ct).ConfigureAwait(false);
        if (!File.Exists(patchedOptiJar)) throw new InvalidOperationException("OptiFine 未生成修补后的客户端文件。");

        await WriteOptiFineStandaloneProfileAsync(installerJarPath, mcVersion, optiVerCoord, expectedVersionId, expectedJsonPath, mcRoot, ct).ConfigureAwait(false);
    }

    private async Task WriteOptiFineStandaloneProfileAsync(
        string installerJarPath,
        string mcVersion,
        string optiVerCoord,
        string expectedVersionId,
        string expectedJsonPath,
        string mcRoot,
        CancellationToken ct)
    {
        string launchWrapperCoord = "net.minecraft:launchwrapper:1.12";
        using (var zip = ZipFile.OpenRead(installerJarPath))
        {
            var lwEntry = zip.Entries.FirstOrDefault(e =>
                e.FullName.StartsWith("launchwrapper-of-", StringComparison.OrdinalIgnoreCase)
                && e.FullName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase));
            if (lwEntry is not null)
            {
                var lwVer = Path.GetFileNameWithoutExtension(lwEntry.Name)["launchwrapper-of-".Length..];
                launchWrapperCoord = $"optifine:launchwrapper-of:{lwVer}";
                var lwDir = Path.Combine(mcRoot, "libraries", "optifine", "launchwrapper-of", lwVer);
                Directory.CreateDirectory(lwDir);
                var lwTarget = Path.Combine(lwDir, $"launchwrapper-of-{lwVer}.jar");
                if (!File.Exists(lwTarget))
                {
                    await using var src = lwEntry.Open();
                    await using var dst = File.Create(lwTarget);
                    await src.CopyToAsync(dst, ct).ConfigureAwait(false);
                }
            }
            else
            {
                await DownloadMavenLibraryAsync(launchWrapperCoord, null, mcRoot, ct).ConfigureAwait(false);
            }
        }

        var versionDir = Path.Combine(mcRoot, "versions", expectedVersionId);
        Directory.CreateDirectory(versionDir);
        var isLegacyArgs = !MinecraftVersionHelper.IsAtLeast(mcVersion, "1.13");
        var vanillaLegacyArgs = isLegacyArgs ? TryReadVanillaMinecraftArguments(mcRoot, mcVersion) : null;
        object profile = isLegacyArgs
            ? new
            {
                id = expectedVersionId,
                inheritsFrom = mcVersion,
                jar = mcVersion,
                time = DateTimeOffset.UtcNow,
                releaseTime = DateTimeOffset.UtcNow,
                type = "release",
                mainClass = "net.minecraft.launchwrapper.Launch",
                minecraftArguments = string.IsNullOrWhiteSpace(vanillaLegacyArgs)
                    ? "--username ${auth_player_name} --version ${version_name} --gameDir ${game_directory} --assetsDir ${assets_root} --assetIndex ${assets_index_name} --uuid ${auth_uuid} --accessToken ${auth_access_token} --userType ${user_type} --versionType ${version_type} --tweakClass optifine.OptiFineTweaker"
                    : $"{vanillaLegacyArgs} --tweakClass optifine.OptiFineTweaker",
                libraries = new object[]
                {
                    new { name = $"optifine:OptiFine:{optiVerCoord}" },
                    new { name = launchWrapperCoord }
                }
            }
            : new
            {
                id = expectedVersionId,
                inheritsFrom = mcVersion,
                jar = mcVersion,
                time = DateTimeOffset.UtcNow,
                releaseTime = DateTimeOffset.UtcNow,
                type = "release",
                mainClass = "net.minecraft.launchwrapper.Launch",
                arguments = new { game = new[] { "--tweakClass", "optifine.OptiFineTweaker" } },
                libraries = new object[]
                {
                    new { name = $"optifine:OptiFine:{optiVerCoord}" },
                    new { name = launchWrapperCoord }
                }
            };
        var temp = expectedJsonPath + ".tmp-" + Guid.NewGuid().ToString("N");
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(profile, new JsonSerializerOptions { WriteIndented = true }), ct).ConfigureAwait(false);
        File.Move(temp, expectedJsonPath, overwrite: true);
    }

    internal static string? ResolveMavenLibraryPath(JsonElement library, string coordinate)
    {
        // Legacy Fabric publishes native archives only with a classifier, without a downloads block.
        if (library.TryGetProperty("natives", out var natives) && natives.ValueKind == JsonValueKind.Object)
        {
            var platform = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "osx" : "linux";
            if (!natives.TryGetProperty(platform, out var classifier) || classifier.GetString() is not { Length: > 0 } value)
                return null;
            coordinate += ":" + value.Replace("${arch}", Environment.Is64BitProcess ? "64" : "32", StringComparison.Ordinal);
        }
        return BuildMavenRelativePath(coordinate);
    }

    internal static bool LibraryAppliesToCurrentSystem(JsonElement library)
    {
        if (!library.TryGetProperty("rules", out var rules) || rules.ValueKind != JsonValueKind.Array) return true;
        var platform = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        var arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        var allowed = false;
        foreach (var rule in rules.EnumerateArray())
        {
            if (rule.TryGetProperty("os", out var os))
            {
                if (os.TryGetProperty("name", out var name) && name.GetString() != platform) continue;
                if (os.TryGetProperty("arch", out var architecture)
                    && !Regex.IsMatch(arch, architecture.GetString() ?? "", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100))) continue;
                if (os.TryGetProperty("version", out var version)
                    && !Regex.IsMatch(Environment.OSVersion.Version.ToString(), version.GetString() ?? "",
                        RegexOptions.None, TimeSpan.FromMilliseconds(100))) continue;
            }
            allowed = rule.TryGetProperty("action", out var action) && action.GetString() == "allow";
        }
        return allowed;
    }

    private static string ResolveLibraryFile(string root, string relative)
    {
        var parts = relative.Replace('\\', '/').Split('/');
        foreach (var segment in parts) VersionProfile.RequireName(segment);
        return Path.Combine(root, "libraries", Path.Combine(parts));
    }

    private static async Task<bool> IsValidLibraryAsync(string path, long? size, string? sha1, CancellationToken ct)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length == 0 || (size > 0 && file.Length != size)) return false;
        if (string.IsNullOrWhiteSpace(sha1)) return true;
        await using var input = File.OpenRead(path);
        var actual = Convert.ToHexString(await SHA1.HashDataAsync(input, ct).ConfigureAwait(false));
        return actual.Equals(sha1, StringComparison.OrdinalIgnoreCase);
    }

    internal async Task DownloadProfileLibrariesAsync(JsonElement root, string mcRoot, CancellationToken ct,
        string? skipSelfArtifactPrefix = null, bool prefetchOnly = false)
    {
        if (!root.TryGetProperty("libraries", out var libraries) || libraries.ValueKind != JsonValueKind.Array) return;
        var download = (await _settings.GetAsync(ct).ConfigureAwait(false)).Download;
        var concurrency = Math.Clamp(download.MaxConcurrentThreads, 1, 32);
        var preferOfficial = DownloadNetworkPolicy.GameMode(download) is 2 or 3;
        var reuse = new GameFileReuse(download, Path.TrimEndingDirectorySeparator(Path.GetFullPath(mcRoot)));
        // Validate the entire classpath before starting any writes. Older profiles
        // may repeat a path with the checksum only on the last occurrence.
        var reserved = new Dictionary<string, (string Path, string? Name, long? Size, string? Hash, List<string> Urls)>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var lib in libraries.EnumerateArray().Where(LibraryAppliesToCurrentSystem))
        {
            ct.ThrowIfCancellationRequested();
            string? url = null;
            string? path = null;
            string? sha1 = null;
            long? size = null;
            var coordName = lib.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
            if (!string.IsNullOrWhiteSpace(skipSelfArtifactPrefix)
                && !string.IsNullOrWhiteSpace(coordName)
                && coordName.StartsWith(skipSelfArtifactPrefix, StringComparison.OrdinalIgnoreCase)
                && coordName.Contains(":client", StringComparison.OrdinalIgnoreCase))
                continue;

            if (lib.TryGetProperty("downloads", out var downloads) && downloads.TryGetProperty("artifact", out var artifact))
            {
                url = artifact.TryGetProperty("url", out var u) ? u.GetString() : null;
                path = artifact.TryGetProperty("path", out var p) ? p.GetString() : null;
                sha1 = artifact.TryGetProperty("sha1", out var s) ? s.GetString() : null;
                if (artifact.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var szv)) size = szv;
            }
            else if (downloads.ValueKind == JsonValueKind.Object && downloads.TryGetProperty("classifiers", out _))
            {
                // Native-only entries have no unclassified jar. The launcher installs
                // the architecture-specific classifier during file verification.
                continue;
            }
            else if (!string.IsNullOrWhiteSpace(coordName))
            {
                path = ResolveMavenLibraryPath(lib, coordName);
                if (!string.IsNullOrWhiteSpace(path))
                {
                    var baseRepo = lib.TryGetProperty("url", out var repoEl) && repoEl.GetString() is { Length: > 0 } r
                        ? r.TrimEnd('/') + "/"
                        : "https://libraries.minecraft.net/";
                    url = baseRepo + path;
                }
            }
            // No URL means an embedded archive entry or a product of an installer processor.
            if (string.IsNullOrWhiteSpace(url)) continue;
            if (!lib.TryGetProperty("natives", out _))
            {
                if (lib.TryGetProperty("sha1", out var directHash) && directHash.ValueKind != JsonValueKind.Null)
                {
                    if (directHash.ValueKind != JsonValueKind.String)
                        throw new InvalidDataException($"运行库校验信息格式无效：{coordName ?? path}");
                    if (directHash.GetString()?.Trim() is { Length: > 0 } hash)
                    {
                        if (!string.IsNullOrWhiteSpace(sha1) && !string.Equals(sha1.Trim(), hash, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException($"运行库校验信息不一致：{coordName ?? path}");
                        sha1 = hash;
                    }
                }
                if (lib.TryGetProperty("size", out var directSize) && directSize.ValueKind == JsonValueKind.Number &&
                    directSize.TryGetInt64(out var length) && length > 0)
                {
                    if (size > 0 && size != length) throw new InvalidDataException($"运行库大小信息不一致：{coordName ?? path}");
                    size = length;
                }
            }
            if (string.IsNullOrWhiteSpace(path) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || uri.Scheme is not ("http" or "https"))
                throw new InvalidDataException($"运行库路径或仓库地址无效：{coordName}");
            var target = ResolveLibraryFile(mcRoot, path);
            sha1 = string.IsNullOrWhiteSpace(sha1) ? null : sha1.Trim();
            if (sha1 is not null && (sha1.Length != 40 || !sha1.All(Uri.IsHexDigit)))
                throw new InvalidDataException($"运行库校验信息格式无效：{coordName ?? path}");
            if (size is <= 0) size = null;
            if (reserved.TryGetValue(target, out var previous))
            {
                if ((previous.Hash != null && sha1 != null && !string.Equals(previous.Hash, sha1, StringComparison.OrdinalIgnoreCase))
                    || previous.Size > 0 && size > 0 && previous.Size != size)
                    throw new InvalidDataException($"运行库清单含有相互冲突的校验信息：{coordName ?? path}");
                if (!previous.Urls.Contains(url, StringComparer.Ordinal)) previous.Urls.Add(url);
                reserved[target] = (previous.Path, previous.Name ?? coordName, previous.Size ?? size, previous.Hash ?? sha1, previous.Urls);
            }
            else reserved[target] = (path, coordName, size, sha1, [url]);
        }

        using var libraryFiles = InstallTransferScope.TrackFiles(reserved.Count);
        await Parallel.ForEachAsync(reserved, new ParallelOptions
        {
            MaxDegreeOfParallelism = concurrency, CancellationToken = ct
        }, async (pair, token) =>
        {
            try
            {
                var target = pair.Key;
                var (path, coordName, size, sha1, originals) = pair.Value;
                await InstallTransferScope.WaitAsync(token).ConfigureAwait(false);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (await IsValidLibraryAsync(target, size, sha1, token).ConfigureAwait(false)) return;
                if (sha1 is { Length: 40 } && GameInstallWorkspace.GetSharedLibraryPath(mcRoot, path) is { } shared &&
                    await GameFileReuse.TryCopyAsync(Path.GetFullPath(Path.Combine(mcRoot, "..", "..")),
                        shared, target, size, sha1, InstallTransferScope.WaitAsync, token).ConfigureAwait(false)) return;

                if (reuse.Enabled && await reuse.TryRestoreAsync(target, "libraries", path, size, sha1,
                    InstallTransferScope.WaitAsync, token).ConfigureAwait(false)) return;

                var mirrors = originals.SelectMany(url => RewriteLibraryToBmclapiCandidates(url, path));
                var candidates = preferOfficial ? originals.Concat(mirrors) : mirrors.Concat(originals);
                var verified = await DownloadFileWithVerificationAsync(candidates.Distinct(StringComparer.Ordinal).ToArray(),
                    target, sha1, size, token, verifyJar: sha1 is null && path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
                        && originals.Any(IsProfileRepository)).ConfigureAwait(false);
                if (!verified && !prefetchOnly)
                    throw new IOException($"下载或校验运行库失败：{coordName ?? path}");
            }
            finally { libraryFiles?.Completed(); }
        }).ConfigureAwait(false);
    }

    private static IReadOnlyList<string> RewriteLibraryToBmclapiCandidates(string originalUrl, string mavenPath)
    {
        if (originalUrl.Contains("bmclapi2.bangbang93.com", StringComparison.OrdinalIgnoreCase)) return [];
        var clean = mavenPath.TrimStart('/');
        if (originalUrl.Contains("libraries.minecraft.net", StringComparison.OrdinalIgnoreCase))
            return ["https://bmclapi2.bangbang93.com/maven/" + clean, "https://bmclapi2.bangbang93.com/libraries/" + clean];
        if (originalUrl.Contains("maven.minecraftforge.net", StringComparison.OrdinalIgnoreCase)
            || originalUrl.Contains("files.minecraftforge.net", StringComparison.OrdinalIgnoreCase)
            || originalUrl.Contains("maven.neoforged.net", StringComparison.OrdinalIgnoreCase)
            || originalUrl.Contains("maven.fabricmc.net", StringComparison.OrdinalIgnoreCase)
            || originalUrl.Contains("maven.quiltmc.org", StringComparison.OrdinalIgnoreCase)
            || originalUrl.Contains("maven.legacyfabric.net", StringComparison.OrdinalIgnoreCase))
            return ["https://bmclapi2.bangbang93.com/maven/" + clean];
        return [];
    }

    private async Task<int> GetConfiguredDownloadConcurrencyAsync(CancellationToken ct)
    {
        var settings = await _settings.GetAsync(ct).ConfigureAwait(false);
        return Math.Clamp(settings.Download.MaxConcurrentThreads, 1, 32);
    }

    public Task<ImmutableArray<WorldSaveEntry>> GetSavesAsync(Guid instanceId, CancellationToken ct = default) =>
        ReadSavesAsync(instanceId, includeSize: true, ct);

    public Task<ImmutableArray<WorldSaveEntry>> GetSaveTargetsAsync(Guid instanceId, CancellationToken ct = default) =>
        ReadSavesAsync(instanceId, includeSize: false, ct);

    private async Task<ImmutableArray<WorldSaveEntry>> ReadSavesAsync(Guid instanceId, bool includeSize, CancellationToken ct)
    {
        var inst = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            var savesDir = WorldFolder(inst);
            if (!Directory.Exists(savesDir)) return ImmutableArray<WorldSaveEntry>.Empty;

            var list = new List<WorldSaveEntry>();
            foreach (var dir in Directory.EnumerateDirectories(savesDir))
            {
                ct.ThrowIfCancellationRequested();
                if (Path.GetFileName(dir).StartsWith(".nexo-import-", StringComparison.OrdinalIgnoreCase)
                    || File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) continue;
                var levelDat = ResolveLevelDatPath(dir);
                if (levelDat is null || File.GetAttributes(levelDat).HasFlag(FileAttributes.ReparsePoint)) continue;
                WorldSaveDetails details;
                try { details = ReadAvailableWorld(dir, levelDat); }
                catch (Exception) { continue; }

                var dpDir = Path.Combine(dir, "datapacks");
                var dpCount = 0;
                long size = 0;
                try
                {
                    if (Directory.Exists(dpDir) && !File.GetAttributes(dpDir).HasFlag(FileAttributes.ReparsePoint))
                        dpCount = Directory.EnumerateFileSystemEntries(dpDir).Count(path => Directory.Exists(path)
                            || path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                            || path.EndsWith(".zip.disabled", StringComparison.OrdinalIgnoreCase));
                    if (includeSize)
                        foreach (var f in WorldFiles(dir, ignoreInaccessible: true))
                        {
                            ct.ThrowIfCancellationRequested();
                            size += f.Length;
                        }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                var icon = new FileInfo(Path.Combine(dir, "icon.png"));
                var hasIcon = icon.Exists && !icon.Attributes.HasFlag(FileAttributes.ReparsePoint) && icon.Length is > 0 and <= 4 * 1024 * 1024;
                list.Add(new WorldSaveEntry(details.Name, dir, details.GameModeLabel, size,
                    Directory.GetLastWriteTime(dir), dpCount, details.LastPlayed, hasIcon ? icon.FullName : null)
                    { IconWrittenUtc = hasIcon ? icon.LastWriteTimeUtc : default, IconSize = hasIcon ? icon.Length : 0 });
            }

            return list.OrderByDescending(x => x.LastPlayed ?? x.LastModified).ToImmutableArray();
        }, ct).ConfigureAwait(false);
    }

    public async Task<WorldSaveDetails> GetSaveDetailsAsync(Guid instanceId, string savePath, CancellationToken ct = default)
    {
        var instance = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        var fullSavePath = ValidateSavePath(instance, savePath);
        var levelDatPath = ResolveLevelDatPath(fullSavePath)
            ?? throw new FileNotFoundException("存档中缺少 level.dat。", Path.Combine(fullSavePath, "level.dat"));
        return await Task.Run(() => ReadAvailableWorld(fullSavePath, levelDatPath), ct).ConfigureAwait(false);
    }

    private static WorldSaveDetails ReadAvailableWorld(string folder, string level)
    {
        var fallback = Path.Combine(folder, "level.dat_old");
        try { return ReadSaveDetails(folder, level); }
        catch (Exception ex) when (ex is not OutOfMemoryException && !FileNames.Equals(level, fallback) &&
            new FileInfo(fallback) is { Exists: true, LinkTarget: null })
        {
            return ReadSaveDetails(folder, fallback);
        }
    }

    private static WorldSaveDetails ReadSaveDetails(string fullSavePath, string levelDatPath)
    {
        var nbt = new NbtFile();
        using (var stream = new FileStream(levelDatPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: false))
            nbt.LoadFromStream(stream, NbtCompression.AutoDetect);
        var data = nbt.RootTag.Get<NbtCompound>("Data")
            ?? throw new InvalidDataException("存档 level.dat 中缺少 Data 标签。");
        var dataVersion = data.TryGet<NbtInt>("DataVersion", out var dataVersionTag) ? dataVersionTag!.Value : (int?)null;
        var version = data.TryGet<NbtCompound>("Version", out var versionTag) ? versionTag : null;
        var versionName = version?.Get<NbtString>("Name")?.Value;
        var versionId = version?.Get<NbtInt>("Id")?.Value;
        var seed = ReadLong(data, "WorldGenSettings", "seed") ?? ReadLong(data, "RandomSeed")
            ?? ReadExternalSeed(fullSavePath);
        var spawn = ReadSpawn(data);
        var gameMode = ReadGameMode(data, out var isHardcore);
        if (data.TryGet<NbtCompound>("difficulty_settings", out var difficultySettings)
            && difficultySettings!.TryGet<NbtByte>("hardcore", out var modernHardcore))
            isHardcore = modernHardcore!.Value == 1;
        if (isHardcore) gameMode = WorldSaveGameMode.Hardcore;

        var difficulty = ReadDifficulty(data);
        var difficultyLocked = ReadLockedDifficulty(data);
        var allowCommands = data.TryGet<NbtByte>("allowCommands", out var allowCommandsTag)
            && allowCommandsTag!.Value == 1;
        var lastPlayed = ReadUnixMilliseconds(data, "LastPlayed");
        var playTicks = ReadLong(data, "Time") ?? 0L;
        var playTime = TimeSpan.FromSeconds(Math.Max(0, playTicks) / 20d);
        var canEditCommands = versionName is not null || difficulty.HasValue;

        return new WorldSaveDetails(
            data.Get<NbtString>("LevelName")?.Value ?? Path.GetFileName(fullSavePath),
            fullSavePath,
            versionName,
            versionId,
            seed,
            lastPlayed,
            spawn,
            gameMode,
            difficulty,
            difficultyLocked,
            isHardcore,
            allowCommands,
            playTime,
            canEditCommands,
            difficulty.HasValue);
    }

    public async Task<string> ImportSaveArchiveAsync(
        Guid instanceId,
        string archivePath,
        string? overrideName = null,
        CancellationToken ct = default)
    {
        var instance = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        return await ImportWorldToFolderAsync(WorldFolder(instance), archivePath, overrideName, ct)
            .ConfigureAwait(false);
    }

    internal static async Task<string> ImportWorldToFolderAsync(string savesRoot, string archivePath, string? overrideName, CancellationToken ct)
    {
        if (!File.Exists(archivePath) || !string.Equals(Path.GetExtension(archivePath), ".zip", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("请选择包含 Minecraft 世界存档的 ZIP 文件。", archivePath);

        ct.ThrowIfCancellationRequested();
        var folderName = SanitizeSaveFolderName(string.IsNullOrWhiteSpace(overrideName)
            ? Path.GetFileNameWithoutExtension(archivePath) : overrideName);
        var destination = Path.Combine(Path.GetFullPath(savesRoot), folderName);
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new IOException($"已存在同名存档「{folderName}」，请先重命名压缩包或存档。");

        // Stage beside the final folder, even when the game is on a different volume.
        // Only our private staging directory may be cleaned up after a failed move.
        var tempRoot = Path.Combine(savesRoot, ".nexo-import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            await ExtractWorldArchiveSafelyAsync(archivePath, tempRoot, ct).ConfigureAwait(false);
            var saveRoot = FindImportedSaveRoot(tempRoot)
                ?? throw new InvalidDataException("压缩包中没有找到有效的 Minecraft 存档。需要在根目录或唯一子目录中包含 level.dat。");
            await Task.Run(() => PrepareRestoredWorld(saveRoot), ct).ConfigureAwait(false);
            await InstallTransferScope.BeginCommitAsync(ct).ConfigureAwait(false);
            Directory.Move(saveRoot, destination);
            return destination;
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static async Task ExtractWorldArchiveSafelyAsync(string archivePath, string destinationRoot, CancellationToken ct, bool verifyOnly = false)
    {
        const int maxEntries = 250_000;
        const long maxExpandedBytes = 32L * 1024 * 1024 * 1024;
        using var archive = ZipFile.OpenRead(archivePath);
        if (archive.Entries.Count > maxEntries)
            throw new InvalidDataException("压缩包内文件过多，无法安全导入。");

        var root = Path.GetFullPath(destinationRoot) + Path.DirectorySeparatorChar;
        var buffer = new byte[65536];
        var seenPaths = new HashSet<string>(FileNames);
        string? backupRoot = null;
        long totalBytes = 0;
        foreach (var entry in archive.Entries)
        {
            await InstallTransferScope.WaitAsync(ct).ConfigureAwait(false);
            totalBytes = checked(totalBytes + entry.Length);
            if (totalBytes > maxExpandedBytes)
                throw new InvalidDataException("存档压缩包解压后超过 32 GB，无法安全导入。");

            var normalized = entry.FullName.Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(normalized) || normalized.StartsWith('/') || Path.IsPathRooted(normalized)
                || normalized.Split('/').Any(segment => segment is ".." or "." || segment.Contains(':')))
                throw new InvalidDataException("存档压缩包包含无效路径。");

            var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixType == 0xA000)
                throw new InvalidDataException("存档压缩包包含符号链接，无法安全导入。");

            var outputPath = Path.GetFullPath(Path.Combine(destinationRoot, normalized.Replace('/', Path.DirectorySeparatorChar)));
            if (!outputPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !seenPaths.Add(outputPath))
                throw new InvalidDataException("存档压缩包包含越界路径。");
            if (entry.Name.Length == 0)
            {
                Directory.CreateDirectory(outputPath);
                continue;
            }

            // Verification must see the same top-level directories as a real restore.
            if (verifyOnly && normalized.IndexOf('/') is > 0 and var separator)
            {
                backupRoot ??= normalized[..separator];
                if (!normalized.AsSpan(0, separator).Equals(backupRoot, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("备份包含多个存档目录。");
            }
            var materialize = !verifyOnly || FileNames.Equals(entry.Name, "level.dat") || FileNames.Equals(entry.Name, "level.dat_old");
            if (materialize) Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            await using var source = entry.Open();
            await using Stream target = materialize
                ? new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, true)
                : Stream.Null;
            var crc = new ICSharpCode.SharpZipLib.Checksum.Crc32();
            long bytes = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                bytes += read;
                if (bytes > entry.Length) throw new InvalidDataException("存档文件长度异常。");
                crc.Update(new ArraySegment<byte>(buffer, 0, read));
                if (materialize) await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
            if (bytes != entry.Length || (uint)crc.Value != entry.Crc32)
                throw new InvalidDataException($"备份文件损坏：{entry.FullName}");
        }
    }

    private static string? FindImportedSaveRoot(string extractedDirectory)
    {
        if (ResolveLevelDatPath(extractedDirectory) != null) return extractedDirectory;
        var rootDirectories = Directory.EnumerateDirectories(extractedDirectory).ToArray();
        if (rootDirectories.Length != 1) return null;
        return ResolveLevelDatPath(rootDirectories[0]) != null ? rootDirectories[0] : null;
    }

    private static string SanitizeSaveFolderName(string? name)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        invalid.Add('/');
        invalid.Add('\\');
        var clean = new string((name ?? "").Trim().Select(character => invalid.Contains(character) ? '_' : character).ToArray())
            .Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(clean) || clean is "." or "..")
            throw new InvalidDataException("无法从压缩包名称生成有效的存档文件夹名。");
        return clean;
    }

    public async Task<bool> ApplySaveChangesAsync(
        Guid instanceId,
        string savePath,
        WorldSaveChanges changes,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(changes);
        if (changes.IsEmpty) return false;

        var instance = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        var fullSavePath = ValidateSavePath(instance, savePath);
        var levelDatPath = ResolveLevelDatPath(fullSavePath)
            ?? throw new FileNotFoundException("存档中缺少 level.dat。", Path.Combine(fullSavePath, "level.dat"));

        await _saveWriteLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var nbt = new NbtFile();
            await Task.Run(() =>
            {
                using var stream = new FileStream(levelDatPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
                nbt.LoadFromStream(stream, NbtCompression.AutoDetect);
            }, ct).ConfigureAwait(false);

            var data = nbt.RootTag.Get<NbtCompound>("Data")
                ?? throw new InvalidDataException("存档 level.dat 中缺少 Data 标签。");
            var dataVersion = data.TryGet<NbtInt>("DataVersion", out var dataVersionTag) ? dataVersionTag!.Value : (int?)null;
            var modernDifficulty = dataVersion >= 4774 || data.Contains("difficulty_settings");
            var changed = false;

            if (changes.AllowCommands is { } allow && data.Contains("allowCommands"))
            {
                data["allowCommands"] = new NbtByte("allowCommands", (byte)(allow ? 1 : 0));
                changed = true;
            }

            if (modernDifficulty && (changes.Difficulty.HasValue || changes.LockDifficulty.HasValue))
            {
                if (!data.TryGet<NbtCompound>("difficulty_settings", out var settings) || settings is null)
                {
                    settings = new NbtCompound("difficulty_settings");
                    data.Add(settings);
                }
                if (changes.Difficulty is { } difficulty)
                {
                    settings["difficulty"] = new NbtString("difficulty", difficulty switch
                    {
                        WorldSaveDifficulty.Peaceful => "peaceful",
                        WorldSaveDifficulty.Easy => "easy",
                        WorldSaveDifficulty.Hard => "hard",
                        _ => "normal"
                    });
                    changed = true;
                }
                if (changes.LockDifficulty is { } locked)
                {
                    settings["locked"] = new NbtByte("locked", (byte)(locked ? 1 : 0));
                    changed = true;
                }
            }
            else
            {
                if (changes.Difficulty is { } difficulty && data.Contains("Difficulty"))
                {
                    data["Difficulty"] = new NbtByte("Difficulty", (byte)difficulty);
                    changed = true;
                }
                if (changes.LockDifficulty is { } locked && data.Contains("DifficultyLocked"))
                {
                    data["DifficultyLocked"] = new NbtByte("DifficultyLocked", (byte)(locked ? 1 : 0));
                    changed = true;
                }
            }

            if (!changed) return false;
            await WriteLevelDatAtomicallyAsync(levelDatPath, nbt, ct).ConfigureAwait(false);
            return true;
        }
        finally { _saveWriteLock.Release(); }
    }

    private static string ValidateSavePath(GameInstance instance, string savePath)
    {
        var fullPath = DirectChild(WorldFolder(instance), savePath, "存档目录必须属于当前游戏实例。");
        if (!Directory.Exists(fullPath)) throw new InvalidDataException("所选存档不存在。");
        return fullPath;
    }

    private static string? ResolveLevelDatPath(string savePath)
    {
        var primary = Path.Combine(savePath, "level.dat");
        if (File.Exists(primary)) return primary;
        var backup = Path.Combine(savePath, "level.dat_old");
        return File.Exists(backup) ? backup : null;
    }

    private static async Task WriteLevelDatAtomicallyAsync(string sourcePath, NbtFile nbt, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(sourcePath)!;
        var tempPath = Path.Combine(directory, $"level-{Guid.NewGuid():N}.dat.tmp");
        var backupPath = Path.Combine(directory, "level.dat_old");
        var targetPath = Path.Combine(directory, "level.dat");
        var movedCurrent = false;
        try
        {
            await Task.Run(() =>
            {
                using var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
                nbt.SaveToStream(stream, NbtCompression.GZip);
                stream.Flush(flushToDisk: true);
            }, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            if (File.Exists(targetPath))
            {
                File.Move(targetPath, backupPath, overwrite: true);
                movedCurrent = true;
            }
            File.Move(tempPath, targetPath);
        }
        catch
        {
            if (movedCurrent && !File.Exists(targetPath) && File.Exists(backupPath))
            {
                try { File.Move(backupPath, targetPath); } catch { }
            }
            throw;
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    private static long? ReadLong(NbtCompound compound, string key) =>
        compound.TryGet<NbtLong>(key, out var value) ? value!.Value : null;

    private static long? ReadLong(NbtCompound compound, string parent, string key) =>
        compound.TryGet<NbtCompound>(parent, out var nested) && nested!.TryGet<NbtLong>(key, out var value)
            ? value!.Value
            : null;

    private static long? ReadExternalSeed(string savePath)
    {
        var path = Path.Combine(savePath, "data", "minecraft", "world_gen_settings.dat");
        if (!File.Exists(path)) return null;
        try
        {
            var nbt = new NbtFile(path);
            var data = nbt.RootTag.Get<NbtCompound>("data");
            return data is null ? null : ReadLong(data, "seed");
        }
        catch { return null; }
    }

    private static WorldSpawnPoint? ReadSpawn(NbtCompound data)
    {
        if (data.TryGet<NbtCompound>("spawn", out var spawn)
            && spawn!.TryGet<NbtIntArray>("pos", out var position)
            && position!.Value.Length == 3)
            return new WorldSpawnPoint(position[0], position[1], position[2]);
        if (data.TryGet<NbtInt>("SpawnX", out var x)
            && data.TryGet<NbtInt>("SpawnY", out var y)
            && data.TryGet<NbtInt>("SpawnZ", out var z))
            return new WorldSpawnPoint(x!.Value, y!.Value, z!.Value);
        return null;
    }

    private static WorldSaveGameMode ReadGameMode(NbtCompound data, out bool hardcore)
    {
        hardcore = data.TryGet<NbtByte>("hardcore", out var flag) && flag!.Value == 1;
        if (hardcore) return WorldSaveGameMode.Hardcore;
        var mode = data.TryGet<NbtInt>("GameType", out var gameType) ? gameType!.Value : 0;
        return mode switch
        {
            1 => WorldSaveGameMode.Creative,
            2 => WorldSaveGameMode.Adventure,
            3 => WorldSaveGameMode.Spectator,
            _ => WorldSaveGameMode.Survival
        };
    }

    private static WorldSaveDifficulty? ReadDifficulty(NbtCompound data)
    {
        if (data.TryGet<NbtCompound>("difficulty_settings", out var settings)
            && settings!.TryGet<NbtString>("difficulty", out var modern))
        {
            return modern!.Value switch
            {
                "peaceful" => WorldSaveDifficulty.Peaceful,
                "easy" => WorldSaveDifficulty.Easy,
                "normal" => WorldSaveDifficulty.Normal,
                "hard" => WorldSaveDifficulty.Hard,
                _ => null
            };
        }
        return data.TryGet<NbtByte>("Difficulty", out var legacy)
            && legacy!.Value <= (byte)WorldSaveDifficulty.Hard
                ? (WorldSaveDifficulty)legacy.Value
                : null;
    }

    private static bool ReadLockedDifficulty(NbtCompound data) =>
        data.TryGet<NbtCompound>("difficulty_settings", out var settings)
            && settings!.TryGet<NbtByte>("locked", out var modern)
                ? modern!.Value == 1
                : data.TryGet<NbtByte>("DifficultyLocked", out var legacy) && legacy!.Value == 1;

    private static DateTimeOffset? ReadUnixMilliseconds(NbtCompound data, string key)
    {
        var value = ReadLong(data, key);
        if (value is null or <= 0) return null;
        try { return DateTimeOffset.FromUnixTimeMilliseconds(value.Value); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    public async Task<string> RenameSaveAsync(Guid instanceId, string savePath, string newName, CancellationToken ct = default)
    {
        var trimmed = (newName ?? "").Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            throw new ArgumentException("存档名称不能为空。", nameof(newName));

        var instance = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        var fullSavePath = ValidateSavePath(instance, savePath);
        var targetDir = DirectChild(WorldFolder(instance), Path.Combine(WorldFolder(instance), SanitizeSaveFolderName(trimmed)), "存档名称无效。");
        await _saveWriteLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var moving = !FileNames.Equals(fullSavePath, targetDir);
            if (moving && (Directory.Exists(targetDir) || File.Exists(targetDir)))
                throw new IOException("已有同名文件或存档。");
            var level = ResolveLevelDatPath(fullSavePath) ?? throw new IOException("缺少世界数据。");
            var nbt = new NbtFile();
            await Task.Run(() => nbt.LoadFromFile(level, NbtCompression.AutoDetect, null), ct).ConfigureAwait(false);
            var data = nbt.RootTag.Get<NbtCompound>("Data") ?? throw new InvalidDataException("缺少世界数据。");
            data["LevelName"] = new NbtString("LevelName", trimmed);
            if (moving) Directory.Move(fullSavePath, targetDir);
            try
            {
                await WriteLevelDatAtomicallyAsync(Path.Combine(targetDir, Path.GetFileName(level)), nbt, ct).ConfigureAwait(false);
                return moving ? targetDir : fullSavePath;
            }
            catch
            {
                if (moving) Directory.Move(targetDir, fullSavePath);
                throw;
            }
        }
        finally { _saveWriteLock.Release(); }
    }

    public async Task<string> ExportSaveZipAsync(Guid instanceId, string savePath, string outputZipPath, CancellationToken ct = default)
    {
        var instance = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        var fullSave = ValidateSavePath(instance, savePath);
        await WriteWorldArchiveAsync(fullSave, outputZipPath, overwrite: true, ct).ConfigureAwait(false);
        return outputZipPath;
    }

    public async Task<string> BackupSaveAsync(Guid instanceId, string savePath, CancellationToken ct = default)
    {
        var inst = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        var fullSave = ValidateSavePath(inst, savePath);
        var backupsDir = BackupFolder(inst);
        var zipPath = Path.Combine(backupsDir, $"{Path.GetFileName(fullSave)}-{DateTimeOffset.Now:yyyyMMdd-HHmmss-fffffff}.zip");
        await WriteWorldArchiveAsync(fullSave, zipPath, overwrite: false, ct).ConfigureAwait(false);
        try { await VerifyWorldArchiveAsync(zipPath, ct).ConfigureAwait(false); }
        catch { File.Delete(zipPath); throw; }
        return zipPath;
    }

    public async Task<ImmutableArray<SaveBackupEntry>> GetSaveBackupsAsync(Guid instanceId, CancellationToken ct = default)
    {
        var inst = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        var backupDir = BackupFolder(inst);
        if (!Directory.Exists(backupDir)) return [];
        var result = new List<SaveBackupEntry>();
        foreach (var file in Directory.EnumerateFiles(backupDir, "*.zip", SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(file);
                result.Add(new SaveBackupEntry(file, info.Name, info.Length, info.LastWriteTime));
            }
            catch { }
        }
        return result.OrderByDescending(x => x.CreatedAt).ToImmutableArray();
    }

    public async Task RestoreSaveAsync(Guid instanceId, string backupPath, CancellationToken ct = default)
    {
        var inst = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        var backupDir = BackupFolder(inst);
        var fullBackup = CheckBackupPath(inst, backupPath);

        var tempRoot = Path.Combine(backupDir, ".restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            await ExtractWorldArchiveSafelyAsync(fullBackup, tempRoot, ct).ConfigureAwait(false);
            var restoredRoot = FindImportedSaveRoot(tempRoot);
            if (restoredRoot is null || restoredRoot == tempRoot)
                throw new InvalidDataException("备份中必须包含一个有效的存档目录。");
            await Task.Run(() => PrepareRestoredWorld(restoredRoot), ct).ConfigureAwait(false);
            var saveName = SanitizeSaveFolderName(Path.GetFileName(restoredRoot));
            var savesRoot = WorldFolder(inst);
            Directory.CreateDirectory(savesRoot);
            var target = DirectChild(savesRoot, Path.Combine(savesRoot, saveName), "恢复目录无效。");
            ct.ThrowIfCancellationRequested();
            string? displaced = null;
            if (Directory.Exists(target))
            {
                displaced = target + ".before-restore-" + DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss-fffffff");
                Directory.Move(target, displaced);
            }
            try { Directory.Move(restoredRoot, target); }
            catch
            {
                if (displaced is not null && !Directory.Exists(target)) Directory.Move(displaced, target);
                throw;
            }
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    public async Task DeleteSaveBackupAsync(Guid instanceId, string backupPath, CancellationToken ct = default)
    {
        var inst = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        var fullBackup = CheckBackupPath(inst, backupPath);
        ct.ThrowIfCancellationRequested();
        File.Delete(fullBackup);
    }

    public async Task<ImmutableArray<DatapackEntry>> GetSaveDatapacksAsync(Guid instanceId, string savePath, CancellationToken ct = default)
    {
        var instance = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        var fullSave = ValidateSavePath(instance, savePath);
        var dpDir = DirectChild(fullSave, Path.Combine(fullSave, "datapacks"), "数据包目录无效。");
        if (!Directory.Exists(dpDir)) return ImmutableArray<DatapackEntry>.Empty;

        return await Task.Run(() =>
        {
            var items = new List<DatapackEntry>();
            foreach (var entry in Directory.EnumerateFileSystemEntries(dpDir))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(entry);
                var isDir = Directory.Exists(entry);
                if (!isDir
                    && !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                    && !name.EndsWith(".zip.disabled", StringComparison.OrdinalIgnoreCase))
                    continue;
                var isDisabled = name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
                var displayName = isDisabled ? name[..^".disabled".Length] : name;
                var size = isDir ? 0 : new FileInfo(entry).Length;
                items.Add(new DatapackEntry(displayName, entry, !isDisabled, size));
            }
            return items.OrderByDescending(x => x.IsEnabled).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToImmutableArray();
        }, ct).ConfigureAwait(false);
    }

    public async Task SetDatapackEnabledAsync(Guid instanceId, string datapackPath, bool enabled, CancellationToken ct = default)
    {
        var instance = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        var fullPath = ValidDatapackPath(instance, datapackPath);
        ct.ThrowIfCancellationRequested();
        SwitchFileState(fullPath, enabled);
    }

    public async Task DeleteDatapackAsync(Guid instanceId, string datapackPath, CancellationToken ct = default)
    {
        var instance = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        var fullPath = ValidDatapackPath(instance, datapackPath);
        ct.ThrowIfCancellationRequested();
        await RecycleLocalItemAsync(fullPath, ct).ConfigureAwait(false);
    }

    public async Task DeleteSaveAsync(Guid instanceId, string savePath, CancellationToken ct = default)
    {
        var instance = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        var fullSave = ValidateSavePath(instance, savePath);
        ct.ThrowIfCancellationRequested();
        await RecycleLocalItemAsync(fullSave, ct).ConfigureAwait(false);
    }

    public async Task<ImmutableArray<InstanceResourceEntry>> GetResourcesAsync(Guid instanceId, InstanceResourceKind kind, CancellationToken ct = default, string? schematicFolder = null)
    {
        var inst = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            var folder = ResourceFolder(kind);
            var dir = kind == InstanceResourceKind.Schematic ? SchematicDirectory(inst, schematicFolder)
                : DirectChild(inst.GameDirectory, Path.Combine(inst.GameDirectory, folder), "资源目录无效。");
            if (!Directory.Exists(dir)) return ImmutableArray<InstanceResourceEntry>.Empty;

            var activeShader = kind == InstanceResourceKind.ShaderPack ? ReadActiveShaderName(inst.GameDirectory) : null;
            var activePacks = kind == InstanceResourceKind.ResourcePack ? ReadActiveResourcePacks(inst.GameDirectory) : [];

            var list = new List<InstanceResourceEntry>();
            foreach (var path in Directory.EnumerateFileSystemEntries(dir))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                var attr = File.GetAttributes(path);
                if (attr.HasFlag(FileAttributes.ReparsePoint)) continue;
                var directory = attr.HasFlag(FileAttributes.Directory);
                if (kind != InstanceResourceKind.Screenshot && !directory && !AllowedResourceFile(kind, name)) continue;
                if (kind == InstanceResourceKind.Screenshot)
                {
                    if (Directory.Exists(path)) continue;
                    var ext = Path.GetExtension(name);
                    if (!ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
                        && !ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                        && !ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
                        && !ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase)
                        && !ext.Equals(".webp", StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                var fi = new FileInfo(path);
                var isActive = kind switch
                {
                    InstanceResourceKind.ShaderPack => string.Equals(activeShader, name, StringComparison.OrdinalIgnoreCase),
                    InstanceResourceKind.ResourcePack => activePacks.Contains($"file/{name}", StringComparer.OrdinalIgnoreCase),
                    _ => false
                };
                list.Add(DescribeResource(new InstanceResourceEntry(name, path, kind,
                    fi.Exists ? fi.Length : 0, File.GetLastWriteTimeUtc(path), isActive) { IsDirectory = directory }));
            }
            return list.OrderByDescending(x => x.CanEnterFolder).ThenByDescending(x => x.IsActive).ThenByDescending(x => x.ModifiedAt).ToImmutableArray();
        }, ct).ConfigureAwait(false);
    }

    public async Task SetResourceActiveAsync(Guid instanceId, InstanceResourceEntry resource, bool active, CancellationToken ct = default)
    {
        var inst = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        ValidResourcePath(inst, resource);
        ct.ThrowIfCancellationRequested();
        if (resource.Kind == InstanceResourceKind.ShaderPack)
        {
            // Write both Iris (config/iris.properties) and OptiFine (optionsshaders.txt) cleanly
            var configDir = Path.Combine(inst.GameDirectory, "config");
            Directory.CreateDirectory(configDir);
            UpsertPropertiesKey(Path.Combine(configDir, "iris.properties"), "shaderPack", active ? resource.Name : "(none)");
            UpsertPropertiesKey(Path.Combine(configDir, "iris.properties"), "enableShaders", active ? "true" : "false");
            UpsertPropertiesKey(Path.Combine(inst.GameDirectory, "optionsshaders.txt"), "shaderPack", active ? resource.Name : "(none)");
        }
        else if (resource.Kind == InstanceResourceKind.ResourcePack)
        {
            var optionsFile = Path.Combine(inst.GameDirectory, "options.txt");
            var packs = ReadActiveResourcePacks(inst.GameDirectory).ToList();
            if (!packs.Contains("vanilla", StringComparer.OrdinalIgnoreCase)) packs.Insert(0, "vanilla");
            var token = $"file/{resource.Name}";
            packs.RemoveAll(p => string.Equals(p, token, StringComparison.OrdinalIgnoreCase));
            if (active) packs.Add(token);
            var serialized = JsonSerializer.Serialize(packs);
            UpsertColonOption(optionsFile, "resourcePacks", serialized);
        }
    }

    public async Task DeleteResourceAsync(Guid instanceId, InstanceResourceEntry resource, CancellationToken ct = default)
    {
        var inst = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        var path = ValidResourcePath(inst, resource);
        ct.ThrowIfCancellationRequested();
        if (resource.Kind == InstanceResourceKind.Screenshot)
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length != resource.SizeBytes || file.LastWriteTimeUtc != resource.ModifiedAt.UtcDateTime || file.LinkTarget != null)
                throw new IOException("截图已变化，请刷新后重试。");
        }
        var active = resource.Kind switch
        {
            InstanceResourceKind.ShaderPack => string.Equals(ReadActiveShaderName(inst.GameDirectory), resource.Name, StringComparison.OrdinalIgnoreCase),
            InstanceResourceKind.ResourcePack => ReadActiveResourcePacks(inst.GameDirectory).Contains($"file/{resource.Name}", StringComparer.OrdinalIgnoreCase),
            _ => false
        };
        if (active) await SetResourceActiveAsync(instanceId, resource, false, ct).ConfigureAwait(false);
        try { await RecycleLocalItemAsync(path, ct).ConfigureAwait(false); }
        catch
        {
            if (active && (File.Exists(path) || Directory.Exists(path)))
                await SetResourceActiveAsync(instanceId, resource, true, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<GameInstance> RequireInstanceAsync(Guid id, CancellationToken ct) =>
        await _instances.GetForContentAsync(id, ct).ConfigureAwait(false)
        ?? throw new KeyNotFoundException("未找到指定的游戏实例。");

    private static string GuessZipDestination(string zipPath)
    {
        try
        {
            using var z = ZipFile.OpenRead(zipPath);
            if (z.Entries.Any(e => e.FullName.StartsWith("shaders/", StringComparison.OrdinalIgnoreCase) || e.FullName.Contains("/shaders/", StringComparison.OrdinalIgnoreCase)))
                return "shaderpacks";
            if (z.GetEntry("pack.mcmeta") is not null)
                return "resourcepacks";
        }
        catch { }
        return "resourcepacks";
    }

    private static string? ReadActiveShaderName(string instDir)
    {
        foreach (var f in new[] { Path.Combine(instDir, "config", "iris.properties"), Path.Combine(instDir, "optionsshaders.txt") })
        {
            if (!File.Exists(f)) continue;
            foreach (var line in File.ReadLines(f))
            {
                if (line.StartsWith("shaderPack=", StringComparison.OrdinalIgnoreCase))
                {
                    var val = line["shaderPack=".Length..].Trim();
                    if (!string.IsNullOrEmpty(val) && val != "(none)" && val != "OFF") return val;
                }
            }
        }
        return null;
    }

    private static List<string> ReadActiveResourcePacks(string instDir)
    {
        var options = Path.Combine(instDir, "options.txt");
        if (!File.Exists(options)) return [];
        foreach (var line in File.ReadLines(options))
        {
            if (!line.StartsWith("resourcePacks:", StringComparison.OrdinalIgnoreCase)) continue;
            var raw = line["resourcePacks:".Length..].Trim();
            try { return JsonSerializer.Deserialize<List<string>>(raw)?.Where(x => !string.IsNullOrWhiteSpace(x)).ToList() ?? []; }
            catch (JsonException)
            {
                return [.. raw.Trim('[', ']').Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim().Trim('"'))];
            }
        }
        return [];
    }

    private static void UpsertPropertiesKey(string path, string key, string value)
    {
        var lines = File.Exists(path) ? File.ReadAllLines(path).ToList() : [];
        var prefix = key + "=";
        var idx = lines.FindIndex(l => l.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) lines[idx] = prefix + value;
        else lines.Add(prefix + value);
        File.WriteAllLines(path, lines, Encoding.UTF8);
    }

    private static void UpsertColonOption(string path, string key, string value)
    {
        var lines = File.Exists(path) ? File.ReadAllLines(path).ToList() : [];
        var prefix = key + ":";
        var idx = lines.FindIndex(l => l.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) lines[idx] = prefix + value;
        else lines.Add(prefix + value);
        File.WriteAllLines(path, lines, Encoding.UTF8);
    }

}
