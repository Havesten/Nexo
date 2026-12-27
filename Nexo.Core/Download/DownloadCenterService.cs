using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using CmlLib.Core;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Storage;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Download;

public sealed partial class DownloadCenterService : IDownloadCenterService
{
    private readonly HttpClient _http;
    private readonly IGlobalSettingsService _settings;
    private readonly IInstanceService _instances;
    private readonly IInstanceContentService _content;
    private readonly MinecraftLauncherFactory _launcherFactory;
    private readonly IGameCoreInstallService _gameCoreInstallService;
    private readonly Channel<DownloadTaskProgress> _queue = Channel.CreateUnbounded<DownloadTaskProgress>();
    private readonly ConcurrentDictionary<Guid, DownloadTaskControl> _activeDownloads = new();
    private readonly ConcurrentDictionary<Guid, DownloadRequest> _requests = new();
    private readonly Queue<Guid> _finishedRequests = new();
    private sealed record CachedPage(DateTimeOffset CachedAt, ResourceSearchPage Page, int ModrinthOffset, int CurseOffset);
    private readonly ConcurrentDictionary<(ResourceSearchQuery Query, bool Chinese, int Mode), CachedPage> _searchCache = new();
    private readonly SemaphoreSlim _favLock = new(1, 1);
    private readonly SemaphoreSlim _versionManifestLock = new(1, 1);
    private readonly GlobalBandwidthLimiter _bandwidthLimiter;
    private ImmutableArray<GameVersionManifestItem> _versionManifest;
    private DateTimeOffset _versionManifestCachedAt;
    private int _versionManifestSource = -1;
    private ImmutableArray<GameVersionManifestItem> _archivedManifest;
    private ImmutableArray<FavoriteFolder> _favoriteFolders;
    private static readonly Lazy<IReadOnlyDictionary<string, string>> ModTranslations = new(LoadModTranslations);

    private static readonly (string Id, string Name, string BaseUrl, string ProbeUrl)[] Sources =
    [
        ("bmclapi", "BMCLAPI 镜像源", "https://bmclapi2.bangbang93.com", "https://bmclapi2.bangbang93.com/mc/game/version_manifest_v2.json"),
        ("official", "Minecraft 官方源", "https://piston-meta.mojang.com", "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json"),
        ("modrinth", "Modrinth 社区源", "https://api.modrinth.com", "https://api.modrinth.com/v2/tag/loader")
    ];

    private sealed record DownloadRequest(ResourceSearchItem Item, Guid? TargetInstanceId, string? TargetWorldDirectory,
        ManualDownloadItem? Manual = null, string? SavePath = null)
    {
        public string? MinecraftRoot { get; init; }
        public bool RequiresRegisteredRoot { get; init; }
        public string? LocalPack { get; init; }
        public PackPreview.Archive? Preview { get; init; }
        public string? WorldOutputFolder { get; init; }
        public InstanceModification? Modification { get; init; }
        public GameInstance? Target { get; init; }
        public string? ResourcePath { get; init; }
        public (long Length, DateTime WriteTime)? OriginalFile { get; init; }
    }

    private sealed class InlineProgress(Action<OperationProgress> report) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => report(value);
    }

    private sealed class DownloadTaskControl(CancellationTokenSource cancellation, bool supportsPause, string? instanceName) : IDisposable
    {
        private readonly object _sync = new();
        private TaskCompletionSource _resumeSignal = CreateSignaledSource();
        private DownloadTaskProgress? _lastProgress;
        private bool _isPaused;
        private long _lastPublishMs;
        private bool _cancelling;
        private bool _committing;
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Finished => _finished.Task;
        internal bool PreserveForRetry { get; private set; }
        private Task _cancelCallbacks = Task.CompletedTask;
        internal TransferMetrics Metrics { get; } = new();

        internal DownloadQueueSnapshot Snapshot(long now)
        {
            lock (_sync)
            {
                if (_lastProgress is not { IsActive: true } || _cancelling) return default;
                return new(Metrics.Remaining, Metrics.Connections, Metrics.Sample(now, _isPaused));
            }
        }

        public CancellationToken Token => cancellation.Token;
        public bool SupportsPause { get; } = supportsPause;
        public bool IsTerminal { get { lock (_sync) return _lastProgress is { IsActive: false }; } }
        public bool IsCommitting { get { lock (_sync) return _committing && _lastProgress is { IsActive: true }; } }

        public bool Cancel(ChannelWriter<DownloadTaskProgress> writer, bool forExit = false)
        {
            lock (_sync)
            {
                if (_lastProgress is not { IsActive: true } || _cancelling || _committing) return false;
                PreserveForRetry = forExit;
                _cancelling = true;
                _isPaused = false;
                _cancelCallbacks = cancellation.CancelAsync();
                _resumeSignal.TrySetResult();
                _lastProgress = _lastProgress with
                {
                    Stage = "正在取消…", IsPaused = false, IsCancelling = true, SpeedBytesPerSecond = 0
                };
                writer.TryWrite(_lastProgress);
                return true;
            }
        }

        public async Task WaitIfPausedAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Task wait;
            lock (_sync) wait = _resumeSignal.Task;
            await wait.WaitAsync(ct).ConfigureAwait(false);
        }

        // Once the last move has started a later Cancel must not claim to have
        // prevented it. Never hold the control lock across filesystem operations.
        public bool TryCommit(CancellationToken ct, ChannelWriter<DownloadTaskProgress> writer)
        {
            lock (_sync)
            {
                ct.ThrowIfCancellationRequested();
                if (_isPaused) return false;
                if (_committing) return true;
                _committing = true;
                if (_lastProgress is { IsActive: true })
                {
                    _lastProgress = _lastProgress with { IsCommitting = true, SpeedBytesPerSecond = 0 };
                    writer.TryWrite(_lastProgress);
                }
                return true;
            }
        }

        public bool SetPaused(bool paused, ChannelWriter<DownloadTaskProgress> writer)
        {
            lock (_sync)
            {
                if (_cancelling || _committing || !SupportsPause || _lastProgress is not { IsActive: true } || _isPaused == paused)
                    return false;

                _isPaused = paused;
                if (paused)
                    _resumeSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                else
                    _resumeSignal.TrySetResult();

                Metrics.Sample(Environment.TickCount64, paused: true);
                var update = _lastProgress with { IsPaused = _isPaused, SpeedBytesPerSecond = 0 };
                _lastProgress = update;
                writer.TryWrite(update);
                return true;
            }
        }

        public void Publish(DownloadTaskProgress progress, ChannelWriter<DownloadTaskProgress> writer)
        {
            lock (_sync)
            {
                if (_lastProgress is { IsActive: false } || (_cancelling && progress.IsActive)) return;
                var now = Environment.TickCount64;
                if (progress.IsActive && _lastProgress is not null && now - _lastPublishMs < 70
                    && (_lastProgress.Stage == progress.Stage || progress.Stage.StartsWith("下载游戏文件", StringComparison.Ordinal)))
                    return;
                _lastPublishMs = now;
                if (!progress.IsActive)
                {
                    _isPaused = false;
                    _resumeSignal.TrySetResult();
                }

                var update = progress with
                {
                    NetworkBytes = Metrics.NetworkBytes, ReusedBytes = Metrics.ReusedBytes,
                    IsPaused = _isPaused, SupportsPause = SupportsPause, InstanceName = instanceName,
                    IsCommitting = _committing && progress.IsActive,
                    SpeedBytesPerSecond = _committing ? 0 : progress.SpeedBytesPerSecond
                };
                _lastProgress = update;
                writer.TryWrite(update);
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                _isPaused = false;
                _resumeSignal.TrySetResult();
            }
            _finished.TrySetResult();
            if (_cancelCallbacks.IsCompleted)
            {
                _ = _cancelCallbacks.Exception;
                cancellation.Dispose();
            }
            else _ = _cancelCallbacks.ContinueWith(static (callbacks, state) =>
            {
                _ = callbacks.Exception;
                ((CancellationTokenSource)state!).Dispose();
            }, cancellation, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private static TaskCompletionSource CreateSignaledSource()
        {
            var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            source.SetResult();
            return source;
        }
    }

    public DownloadCenterService(
        [Microsoft.Extensions.DependencyInjection.FromKeyedServices("resources")] HttpClient http,
        IGlobalSettingsService settings,
        IInstanceService instances,
        IInstanceContentService content,
        MinecraftLauncherFactory? launcherFactory = null,
        IGameCoreInstallService? gameCoreInstallService = null,
        GlobalBandwidthLimiter? bandwidthLimiter = null)
    {
        _http = http;
        _settings = settings;
        _instances = instances;
        _content = content;
        _launcherFactory = launcherFactory ?? new MinecraftLauncherFactory();
        _bandwidthLimiter = bandwidthLimiter ?? new GlobalBandwidthLimiter();
        _gameCoreInstallService = gameCoreInstallService
            ?? new GameCoreInstallService(settings, content, _launcherFactory, _bandwidthLimiter);
    }

    public async Task<ImmutableArray<GameVersionManifestItem>> GetGameVersionsAsync(bool includeSnapshots = false, CancellationToken ct = default)
    {
        var versions = await GetAllGameVersionsAsync(ct, includeSnapshots: includeSnapshots).ConfigureAwait(false);
        return includeSnapshots ? versions : versions.Where(v => v.Type == "release").ToImmutableArray();
    }

    public Task<ImmutableArray<GameVersionManifestItem>> RefreshGameVersionsAsync(CancellationToken ct = default)
        => GetAllGameVersionsAsync(ct, refresh: true, includeSnapshots: true);

    private async Task<ImmutableArray<GameVersionManifestItem>> GetAllGameVersionsAsync(CancellationToken ct, bool refresh = false,
        bool includeSnapshots = false)
    {
        await _versionManifestLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var cfg = await _settings.GetAsync(ct).ConfigureAwait(false);
            var mode = DownloadNetworkPolicy.SourceSelection(cfg.Download, catalogue: true);
            if (refresh || _versionManifestSource != mode || _versionManifest.IsDefault ||
                DateTimeOffset.UtcNow - _versionManifestCachedAt >= TimeSpan.FromHours(1))
            {
                var main = await GameVersionCatalog.LoadAsync(_http, cfg.Download, false, refresh, ct).ConfigureAwait(false);
                // Keep an offline list searchable, without announcing it as a new release.
                if (main.IsEmpty)
                {
                    if (_versionManifestSource == mode && !_versionManifest.IsDefaultOrEmpty) return _versionManifest;
                    string[] fallback = ["1.21.11", "1.21.4", "1.21.3", "1.21.1", "1.20.6", "1.20.4", "1.20.1", "1.19.4", "1.19.2", "1.18.2", "1.16.5", "1.12.2"];
                    return [.. fallback.Select(v => new GameVersionManifestItem(v, "release", DateTimeOffset.MinValue))];
                }
                _versionManifest = main;
                _archivedManifest = default;
                _versionManifestSource = mode;
                _versionManifestCachedAt = DateTimeOffset.UtcNow;
            }
            if (!includeSnapshots || mode == 3 || !_versionManifest.Any(x => x.ManifestUrl is not null)) return _versionManifest;
            if (!_archivedManifest.IsDefault) return _archivedManifest;
            var archived = await GameVersionCatalog.LoadAsync(_http, cfg.Download, true, refresh, ct).ConfigureAwait(false);
            _archivedManifest = [.. _versionManifest.Concat(archived).DistinctBy(x => x.Id, StringComparer.OrdinalIgnoreCase)];
            return _archivedManifest;
        }
        finally { _versionManifestLock.Release(); }
    }

    internal static ResourceSearchItem NormalizeFavorite(ResourceSearchItem item)
    {
        var files = item.Files.IsDefault
            ? ImmutableArray<ResourceFileVersion>.Empty
            : item.Files.Select(file => file with
            {
                Dependencies = file.Dependencies.IsDefault ? ImmutableArray<ResourceDependency>.Empty : file.Dependencies,
                SupportedMinecraftVersions = file.SupportedMinecraftVersions.IsDefault ? ImmutableArray<string>.Empty : file.SupportedMinecraftVersions,
                SupportedLoaders = file.SupportedLoaders.IsDefault ? ImmutableArray<string>.Empty : file.SupportedLoaders
            }).ToImmutableArray();

        return item with
        {
            Tags = item.Tags.IsDefault ? ImmutableArray<string>.Empty : item.Tags,
            Files = files,
            Dependencies = item.Dependencies.IsDefault ? ImmutableArray<ResourceDependency>.Empty : item.Dependencies,
            CompanionMods = item.CompanionMods.IsDefault ? ImmutableArray<CompanionModDownload>.Empty : item.CompanionMods
        };
    }

    public async Task<ImmutableArray<ResourceSearchItem>> SearchAsync(ResourceSearchQuery query, CancellationToken ct = default)
        => (await SearchPageAsync(query, ct: ct).ConfigureAwait(false)).Items;

    public Task<ResourceSearchPage> SearchPageAsync(ResourceSearchQuery query, bool refresh = false, CancellationToken ct = default)
        => query.Category == ResourceCategory.Mod
            ? WithAliasesAsync(query, refresh, (q, r) => SearchRawAsync(q, r, ct), ct)
            : SearchRawAsync(query, refresh, ct);

    private async Task<ResourceSearchPage> SearchRawAsync(ResourceSearchQuery query, bool refresh, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var settings = await _settings.GetAsync(ct).ConfigureAwait(false);
        var chinese = settings.Download.PreferChineseModNames;
        var limit = Math.Clamp(query.Limit, 1, 40);
        query = query with
        {
            Page = Math.Max(1, query.Page), Limit = limit, Keyword = query.Keyword?.Trim() ?? "",
            Loader = query.Category is ResourceCategory.Mod or ResourceCategory.Modpack or ResourceCategory.Aggregate ? query.Loader : null,
            ShaderLoader = query.Category == ResourceCategory.Shader ? query.ShaderLoader : null
        };
        var mode = DownloadNetworkPolicy.CommunityMode(settings.Download);
        var cacheKey = (query, chinese, mode);
        if (!refresh && _searchCache.TryGetValue(cacheKey, out var cached)
            && DateTimeOffset.UtcNow - cached.CachedAt < TimeSpan.FromMinutes(3))
            return cached.Page;

        if (query.Category == ResourceCategory.GameCore)
        {
            var versions = await GetAllGameVersionsAsync(ct, refresh, query.IncludeSnapshots).ConfigureAwait(false);
            var results = versions
                .Where(v => query.IncludeSnapshots || v.Type == "release")
                .Where(v => v.Id.Contains(query.Keyword, StringComparison.OrdinalIgnoreCase))
                .Select(v => new ResourceSearchItem(v.Id, $"Minecraft {v.Id}",
                    v.IsPreview ? "快照版" : v.Type == "release" ? "正式版" : "远古版",
                    v.ReleaseTime == DateTimeOffset.MinValue ? "离线版本列表" : $"发布日期：{v.ReleaseTime:yyyy-MM-dd}",
                    v.Id, "gamecore", 0, null, null, null, []));
            return new(results.ToImmutableArray(), false);
        }

        // Each source advances only by the rows actually shown. If one runs out,
        // the other fills the page without losing or repeating any of its rows.
        if (ResourceProjectLink.ParseSingle(query.Keyword) is { } link)
        {
            if ((query.SourceFilter == DownloadSourceFilter.CurseForge && link.Source != "CurseForge")
                || (query.SourceFilter == DownloadSourceFilter.Modrinth && link.Source != "Modrinth"))
                return new([], false, "该链接不属于所选来源。");
            var project = await GetProjectAsync(link, ct).ConfigureAwait(false);
            return project is null ? new([], false, "未找到此链接对应的资源。") : new([project], false);
        }

        if (query.Category == ResourceCategory.Aggregate)
            return await SearchAllSitesAsync(query, refresh, settings.Download.MaxConcurrentThreads, chinese, mode, ct).ConfigureAwait(false);

        var projectType = query.Category.ToString().ToLowerInvariant();
        var tag = query.Tag?.Split('/', 2);
        var mrTag = tag?[^1];
        var cfTag = tag is { Length: 2 } ? tag[0] : null;
        var useMr = query.SourceFilter != DownloadSourceFilter.CurseForge && query.Category != ResourceCategory.World
                    && mrTag != "";
        var useCf = query.SourceFilter != DownloadSourceFilter.Modrinth && cfTag != "" && string.IsNullOrEmpty(query.ShaderLoader);
        if (!useMr && !useCf) return new([], false, "当前来源不支持该筛选条件，请切换来源或重置筛选。");

        var oldForge = query.Loader?.Equals("forge", StringComparison.OrdinalIgnoreCase) == true &&
            MinecraftVersionHelper.TryParseReleaseNumbers(query.MinecraftVersion, out var major, out var minor, out _) &&
            major == 1 && minor < 14;
        var terms = await Task.Run(() => SearchKeywords(query, ct), ct).ConfigureAwait(false);
        var mrQuery = query with { Tag = mrTag, Keyword = terms.Modrinth, Loader = oldForge ? null : query.Loader };
        var cfQuery = query with { Tag = cfTag, Keyword = terms.CurseForge, Loader = oldForge ? null : query.Loader };
        var skip = checked((query.Page - 1) * limit);
        var mrOffset = !useMr ? -1 : useCf ? (skip + 1) / 2 : skip;
        var cfOffset = !useCf ? -1 : useMr ? skip / 2 : skip;
        var seen = new SeenProjects();
        if (query.Page > 1)
        {
            var previous = query with { Page = query.Page - 1 };
            if (!_searchCache.TryGetValue((previous, chinese, mode), out var prior) && query.Page <= 96)
            {
                // A restored category may open directly on page 2 after its cache was evicted.
                // Recover the real cursors; a half-page guess loses rows when a source is short.
                for (var index = 1; index < query.Page; index++)
                {
                    var earlier = await SearchRawAsync(query with { Page = index }, false, ct).ConfigureAwait(false);
                    if (!earlier.HasNext) return new([], false, earlier.SourceWarning);
                }
                _searchCache.TryGetValue((previous, chinese, mode), out prior);
            }
            if (prior is not null)
            {
                mrOffset = prior.ModrinthOffset;
                cfOffset = prior.CurseOffset;
            }
            foreach (var (key, previousPage) in _searchCache)
                if (key.Query.Page < query.Page && (key.Query with { Page = query.Page }) == query &&
                    key.Chinese == chinese && key.Mode == mode)
                    foreach (var item in previousPage.Page.Items)
                    {
                        seen.Add(item);
                        if (item.OtherSource != null) seen.Add(item.OtherSource);
                    }
        }

        var merged = new List<ResourceSearchItem>(limit);
        var mrFailed = false;
        var cfFailed = false;
        for (var batch = 0; batch < 4 && merged.Count < limit; batch++)
        {
            var fetchMr = mrOffset >= 0 && !mrFailed;
            var fetchCf = cfOffset >= 0 && !cfFailed;
            if (!fetchMr && !fetchCf) break;
            var mrTask = fetchMr ? SearchModrinthAsync(mrQuery, projectType, limit + 1, mrOffset, ct)
                : Task.FromResult(ImmutableArray<ResourceSearchItem>.Empty);
            var cfTask = fetchCf ? SearchCurseForgeAsync(cfQuery, projectType, limit + 1, cfOffset, ct)
                : Task.FromResult(ImmutableArray<ResourceSearchItem>.Empty);
            await Task.WhenAll(mrTask, cfTask).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var mr = await mrTask.ConfigureAwait(false);
            var cf = await cfTask.ConfigureAwait(false);
            if (mr.IsDefault) { mrFailed = true; mr = []; }
            if (cf.IsDefault) { cfFailed = true; cf = []; }

            int m = 0, c = 0;
            while (m < mr.Length || c < cf.Length)
            {
                var fromMr = m < mr.Length && (c >= cf.Length || mrOffset + m <= cfOffset + c);
                var item = fromMr ? mr[m] : cf[c];
                // Older Forge projects often omit the tag entirely. Keep untagged results,
                // but discard projects that explicitly target another loader.
                var eligible = !oldForge || LoaderNames(item).Length == 0 || item.Tags.Contains("forge", StringComparer.OrdinalIgnoreCase);
                if (eligible)
                {
                    int alternate = useMr && useCf ? merged.FindIndex(other => other.OtherSource == null &&
                        SameProject(item, other) && SeenProjects.Compatible(item, other)) : -1;
                    if (alternate >= 0)
                    {
                        var first = merged[alternate];
                        merged[alternate] = first with { OtherSource = item,
                            IconUrl = string.IsNullOrWhiteSpace(first.IconUrl) ? item.IconUrl : first.IconUrl };
                        seen.Add(item);
                    }
                    else if (!seen.Contains(item))
                    {
                        if (merged.Count >= limit) break;
                        merged.Add(item);
                        seen.Add(item);
                    }
                }
                if (fromMr) m++; else c++;
            }
            if (fetchMr && !mrFailed) mrOffset = m < mr.Length || mr.Length > limit ? mrOffset + m : -1;
            if (fetchCf && !cfFailed) cfOffset = c < cf.Length || cf.Length > limit ? cfOffset + c : -1;
        }
        var warning = mrFailed && cfFailed ? "Modrinth 和 CurseForge 均未响应。"
            : mrFailed ? "Modrinth 暂时不可用。" : cfFailed ? "CurseForge 暂时不可用。" : null;
        var arr = SortSearchResults(query, await ApplyModTranslationsAsync(merged, chinese, ct).ConfigureAwait(false));
        var page = new ResourceSearchPage(arr, (!mrFailed && mrOffset >= 0) || (!cfFailed && cfOffset >= 0), warning);
        if (warning is not null && arr.IsEmpty) return page;
        ct.ThrowIfCancellationRequested();
        if (refresh)
        {
            foreach (var key in _searchCache.Keys)
                if (key.Query.Page > query.Page && (key.Query with { Page = query.Page }) == query)
                    _searchCache.TryRemove(key, out _);
        }
        if (_searchCache.Count >= 96)
            foreach (var old in _searchCache.OrderBy(pair => pair.Value.CachedAt).Take(24))
                _searchCache.TryRemove(old.Key, out _);
        _searchCache[cacheKey] = new(DateTimeOffset.UtcNow, page, mrOffset, cfOffset);
        return page;
    }

    private async Task<HttpResponseMessage> FetchSearchAsync(string url, bool curse, CancellationToken ct)
    {
        // Retry transient gateway failures once within the existing search timeout.
        // Leave rate limits, invalid filters and cancellation alone.
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd(LauncherRelease.UserAgent);
            request.Headers.Accept.ParseAdd("application/json");
            try
            {
                var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
                if (attempt != 0 || (int)response.StatusCode is not (408 or 502 or 503 or 504)) return response;
                response.Dispose();
            }
            catch (HttpRequestException) when (attempt == 0 && !ct.IsCancellationRequested) { }
            await Task.Delay(180, ct).ConfigureAwait(false);
        }
    }

    private async Task<ImmutableArray<ResourceSearchItem>> SearchModrinthAsync(ResourceSearchQuery query, string projectType, int limit, int offset, CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(9));
            var facetsList = new List<string[]> { new[] { "project_type:" + projectType } };
            if (!string.IsNullOrWhiteSpace(query.MinecraftVersion)) facetsList.Add(["versions:" + query.MinecraftVersion]);
            foreach (var category in new[] { query.Loader, query.Tag, query.ShaderLoader })
                if (!string.IsNullOrWhiteSpace(category)) facetsList.Add(["categories:" + category.ToLowerInvariant()]);
            var facets = JsonSerializer.Serialize(facetsList);
            var index = query.SortOrder switch
            {
                ResourceSortOrder.Downloads => "downloads",
                ResourceSortOrder.Follows => "follows",
                ResourceSortOrder.Newest => "newest",
                ResourceSortOrder.Updated => "updated",
                _ => "relevance"
            };
            var url = $"https://api.modrinth.com/v2/search?query={Uri.EscapeDataString(query.Keyword ?? "")}&limit={limit}&offset={offset}&index={index}&facets={Uri.EscapeDataString(facets)}";
            using var resp = await FetchSearchAsync(url, false, timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return default;

            await using var stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token).ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty("hits", out var hits) || hits.ValueKind != JsonValueKind.Array)
                return default;

            var items = new List<ResourceSearchItem>();
            foreach (var hit in hits.EnumerateArray())
            {
                var id = hit.TryGetProperty("project_id", out var pid) ? pid.GetString() ?? "" : "";
                var title = hit.TryGetProperty("title", out var t) ? t.GetString() ?? id : id;
                var desc = hit.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
                var dl = hit.TryGetProperty("downloads", out var dlEl) && dlEl.TryGetInt64(out var dlVal) ? dlVal : 0L;
                var mcVer = ModrinthGameVersion(hit, query.MinecraftVersion);
                var icon = hit.TryGetProperty("icon_url", out var icEl) ? icEl.GetString() : null;
                var cats = hit.TryGetProperty("categories", out var cEl) && cEl.ValueKind == JsonValueKind.Array
                    ? cEl.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => !string.IsNullOrWhiteSpace(x)).ToImmutableArray()
                    : ImmutableArray<string>.Empty;
                var slug = hit.TryGetProperty("slug", out var slugEl) ? slugEl.GetString() : null;
                items.Add(new ResourceSearchItem(id, title, "Modrinth", desc, mcVer, projectType, dl, null, icon, null, cats,
                    TranslationKey: slug, Author: Field(hit, "author"))
                {
                    Compatibility = FormatCompatibility(Values(hit, "versions"), cats),
                    SearchVersions = VersionGroups(Values(hit, "versions")),
                    SearchUpdated = LastChange(hit, "date_modified")
                });
            }
            return items.ToImmutableArray();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException or InvalidOperationException)
        {
            return default;
        }
    }

    private async Task<ImmutableArray<ResourceSearchItem>> SearchCurseForgeAsync(ResourceSearchQuery query, string projectType, int limit, int offset, CancellationToken ct)
    {
        try
        {
            var classId = ResourceProjectLink.CurseClassId(projectType);
            var sortField = query.SortOrder switch
            {
                ResourceSortOrder.Relevance => 4,
                ResourceSortOrder.Downloads => 6,
                ResourceSortOrder.Follows => 2,
                ResourceSortOrder.Newest => 11,
                ResourceSortOrder.Updated => 3,
                _ => 2
            };
            var url = $"https://mod.mcimirror.top/curseforge/v1/mods/search?gameId=432&classId={classId}&sortField={sortField}&sortOrder=desc&pageSize={limit}&index={offset}";
            if (int.TryParse(query.Tag, out var categoryId)) url += "&categoryId=" + categoryId;
            var loader = query.Loader?.ToLowerInvariant() switch
            {
                "forge" => 1, "liteloader" => 3, "fabric" => 4, "quilt" => 5, "neoforge" => 6, _ => 0
            };
            if (loader > 0) url += "&modLoaderType=" + loader;
            if (!string.IsNullOrWhiteSpace(query.Keyword)) url += "&searchFilter=" + Uri.EscapeDataString(query.Keyword.Trim());
            if (!string.IsNullOrWhiteSpace(query.MinecraftVersion)) url += "&gameVersion=" + Uri.EscapeDataString(query.MinecraftVersion);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            using var response = await FetchSearchAsync(url, true, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return default;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
            var data = doc.RootElement.TryGetProperty("data", out var d) ? d : doc.RootElement;
            if (data.ValueKind != JsonValueKind.Array) return default;
            var result = new List<ResourceSearchItem>();
            foreach (var item in data.EnumerateArray())
            {
                if (!item.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out var id)) continue;
                var title = item.TryGetProperty("name", out var n) ? n.GetString() ?? id.ToString() : id.ToString();
                var summary = item.TryGetProperty("summary", out var s) ? s.GetString() ?? "" : "";
                var downloads = item.TryGetProperty("downloadCount", out var dc) && dc.TryGetInt64(out var dl) ? dl : 0;
                var icon = item.TryGetProperty("logo", out var logo) && logo.ValueKind == JsonValueKind.Object ? Field(logo, "thumbnailUrl") ?? Field(logo, "url") : null;
                var gameVer = query.MinecraftVersion ?? "";
                if (string.IsNullOrWhiteSpace(gameVer) && item.TryGetProperty("latestFilesIndexes", out var lfi) && lfi.ValueKind == JsonValueKind.Array)
                {
                    foreach (var idx in lfi.EnumerateArray())
                    {
                        if (idx.TryGetProperty("gameVersion", out var gv) && gv.GetString() is { Length: > 0 } gvs)
                        {
                            gameVer = gvs;
                            break;
                        }
                    }
                }
                var slug = item.TryGetProperty("slug", out var slugEl) ? slugEl.GetString() : null;
                var authors = item.TryGetProperty("authors", out var authorList) && authorList.ValueKind == JsonValueKind.Array
                    ? string.Join("、", authorList.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.Object)
                        .Select(a => a.TryGetProperty("name", out var name) ? name.GetString() : null).Where(x => !string.IsNullOrWhiteSpace(x)))
                    : null;
                var tags = CurseTags(item);
                var supported = item.TryGetProperty("latestFilesIndexes", out var indices) && indices.ValueKind == JsonValueKind.Array
                    ? indices.EnumerateArray().Select(i => Field(i, "gameVersion")).OfType<string>().ToArray() : [];
                result.Add(new ResourceSearchItem(id.ToString(), title, "CurseForge", summary,
                    gameVer, projectType, downloads, null, icon, null, tags, TranslationKey: slug, Author: authors)
                {
                    Compatibility = FormatCompatibility(supported, tags),
                    SearchVersions = VersionGroups(supported),
                    SearchUpdated = LastChange(item, "dateModified")
                });
            }
            return result.ToImmutableArray();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException or InvalidOperationException)
        {
            return default;
        }
    }

    public Task<Guid> EnqueueInstallAsync(ResourceSearchItem item, Guid? targetInstanceId = null,
        CancellationToken ct = default, string? targetWorldDirectory = null)
        => EnqueueAsync(new DownloadRequest(item, targetInstanceId, targetWorldDirectory), ct);

    public Task<Guid> EnqueueResourceSaveAsync(ResourceSearchItem item, string destination, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(destination) || string.IsNullOrWhiteSpace(item.DownloadUrl)
            || item.Loader is not ("mod" or "modpack" or "world" or "resourcepack" or "datapack" or "shader"))
            throw new InvalidOperationException("请先选择要保存的资源版本。");
        var output = Path.GetFullPath(destination);
        VersionProfile.RequireName(Path.GetFileName(output));
        return EnqueueAsync(new DownloadRequest(item, null, null, SavePath: output), ct);
    }

    public Task<Guid> EnqueueWorldDownloadAsync(ResourceSearchItem item, string folder, CancellationToken ct = default)
    {
        if (item.Loader != "world" || string.IsNullOrWhiteSpace(item.DownloadUrl) || string.IsNullOrWhiteSpace(folder))
            throw new InvalidOperationException("请指定世界文件和保存目录。");
        return EnqueueAsync(new DownloadRequest(item, null, null) { WorldOutputFolder = Path.GetFullPath(folder) }, ct);
    }

    public Task<Guid> EnqueueModificationAsync(InstanceModification change, CancellationToken ct = default)
    {
        var current = change.Original;
        var game = VersionProfile.RequireName(change.GameVersion);
        var name = VersionProfile.RequireName(Path.GetFileName(Path.TrimEndingDirectorySeparator(current.Directory)));
        var item = new ResourceSearchItem(current.Id.ToString("N"), $"{(change.Reinstall ? "重装" : "修改")} {current.Name}",
            "Minecraft", current.VersionAndLoadersSummary, game, "gamecore", 0, 100, null, null, [],
            SelectedLoader: change.Loaders.FirstOrDefault(l => l.Type != LoaderType.Vanilla)?.Type.ToString(),
            CustomInstanceName: name);
        return EnqueueAsync(new DownloadRequest(item, current.Id, null)
        {
            MinecraftRoot = current.MinecraftRoot(""), Modification = change
        }, ct);
    }

    public async Task<Guid> EnqueuePackPreviewAsync(PackPreview preview, string? name = null, CancellationToken ct = default)
    {
        var customName = string.IsNullOrWhiteSpace(name) ? null : VersionProfile.RequireName(name.Trim());
        var archive = preview.TakeArchive();
        try
        {
            var item = preview.Resource ?? new ResourceSearchItem("local", preview.Name, "本地导入", "",
                preview.Game, "modpack", 0, null, null, null, []);
            return await EnqueueAsync(new DownloadRequest(item with { CustomInstanceName = customName }, null, null)
            {
                LocalPack = preview.Resource is null ? archive.Path : null, Preview = archive
            }, ct).ConfigureAwait(false);
        }
        catch { archive.Dispose(); throw; }
    }

    public Task<Guid> EnqueueModpackImportAsync(string archivePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        var path = Path.GetFullPath(archivePath);
        if (!File.Exists(path)) throw new FileNotFoundException("未找到指定的整合包文件。", path);
        var item = new ResourceSearchItem("local", Path.GetFileName(path), "本地导入", "", "", "modpack",
            0, null, null, null, []);
        return EnqueueAsync(new DownloadRequest(item, null, null) { LocalPack = path }, ct);
    }

    public Task<Guid> EnqueueManualDownloadAsync(ManualDownloadItem item, string destination, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        if (!item.IsClient && !destination.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("安装器与服务端文件必须保存为 .jar 文件。");
        var descriptor = new ResourceSearchItem(item.Version, item.Title, "手动安装", "", item.GameVersion,
            "manual", 0, null, null, null, []);
        return EnqueueAsync(new DownloadRequest(descriptor, null, null, item, Path.GetFullPath(destination)), ct);
    }

    public Task<Guid> EnqueueCustomDownloadAsync(string address, string folder, string name, CancellationToken ct = default)
    {
        if (!CustomDownload.TrySource(address, out var source))
            throw new ArgumentException("请输入 HTTP、HTTPS 地址或共享文件路径。");
        var output = CustomDownload.Destination(folder, name);
        var item = new ResourceSearchItem("custom", name, "自定义下载", "", "", "custom",
            0, null, null, source.AbsoluteUri, [], SelectedFileName: name);
        return EnqueueAsync(new DownloadRequest(item, null, null, SavePath: output), ct);
    }

    private static string GameInstallName(ResourceSearchItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.CustomInstanceName))
            return VersionProfile.RequireName(item.CustomInstanceName.Trim());

        var loader = ParseGameCoreLoader(item.SelectedLoader);
        var suffix = loader == LoaderType.Vanilla ? "" : $" {loader}";
        return VersionProfile.RequireName($"Minecraft {item.MinecraftVersion}{suffix}");
    }

    private async Task<Guid> EnqueueAsync(DownloadRequest request, CancellationToken ct, Guid? replaces = null)
    {
        ct.ThrowIfCancellationRequested();
        var (item, targetInstanceId, targetWorldDirectory, _, _) = request;
        var directories = (await _settings.GetAsync(ct).ConfigureAwait(false)).Download;
        CheckRegisteredRoot(request, directories);
        string? validatedWorldDirectory = null;
        if (request.SavePath is null && string.Equals(item.Loader, "datapack", StringComparison.OrdinalIgnoreCase))
        {
            if (targetInstanceId is not { } instanceId || string.IsNullOrWhiteSpace(targetWorldDirectory))
                throw new InvalidOperationException("下载数据包前，请先选择要安装到的游戏版本和世界存档。");
            var saves = await _content.GetSaveTargetsAsync(instanceId, ct).ConfigureAwait(false);
            var selectedSave = saves.FirstOrDefault(save =>
                string.Equals(Path.GetFullPath(save.DirectoryPath), Path.GetFullPath(targetWorldDirectory), StringComparison.OrdinalIgnoreCase));
            if (selectedSave is null)
                throw new InvalidOperationException("目标世界不存在或不属于当前游戏版本，请重新选择世界。");
            validatedWorldDirectory = Path.GetFullPath(selectedSave.DirectoryPath);
        }

        if (targetInstanceId is { } targetId && request.SavePath is null &&
            !string.Equals(item.Loader, "gamecore", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(item.Loader, "modpack", StringComparison.OrdinalIgnoreCase))
        {
            var target = await CheckDownloadTargetAsync(targetId, request.Target, validatedWorldDirectory, ct).ConfigureAwait(false);
            var root = target.MinecraftRoot("");
            request = request with
            {
                Target = target,
                MinecraftRoot = root,
                // Explicit standalone instances can live outside the configured game directories.
                RequiresRegisteredRoot = request.RequiresRegisteredRoot || IsRegisteredRoot(directories, root)
            };
        }
        var minecraftRoot = request.MinecraftRoot ?? directories.DefaultMinecraftDirectory;
        if (request.SavePath is null && item.Loader is "gamecore" or "modpack")
        {
            request = request with { MinecraftRoot = minecraftRoot, RequiresRegisteredRoot = true };
            CheckRegisteredRoot(request, directories);
        }
        // Reserve the actual destination before exposing the task. The same name can
        // be installed in another game root, but two loaders cannot share one folder.
        ct.ThrowIfCancellationRequested();
        var gameName = string.Equals(item.Loader, "gamecore", StringComparison.OrdinalIgnoreCase)
            ? GameInstallName(item) : null;
        using var reservation = gameName is null ? null
            : GameInstallWorkspace.ReservePath(Path.Combine(minecraftRoot, "versions", gameName));
        if (request.Modification is { } modification)
            await _instances.ValidateEditAsync(modification.Original, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var prepared = request with { TargetWorldDirectory = validatedWorldDirectory, MinecraftRoot = minecraftRoot };
        return (await ScheduleAsync([(prepared, reservation)], ct, replaces).ConfigureAwait(false))[0];
    }

    private void Schedule(Guid taskId, DownloadRequest request, GameInstallWorkspace.PathLease? reservation, CancellationToken ct)
    {
        var item = request.Item;
        var taskCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var taskControl = new DownloadTaskControl(taskCts, IsPausableResource(item), item.CustomInstanceName ?? request.Target?.Name);
        if (!_activeDownloads.TryAdd(taskId, taskControl))
        {
            taskControl.Dispose();
            throw new InvalidOperationException("无法创建下载任务。");
        }

        // A retry reopens the local source or downloads the selected release again.
        _requests[taskId] = request.Preview is null ? request : request with { Preview = null };
        ReportProgress(new DownloadTaskProgress(taskId, item.Title, "等待开始", 0, item.SizeBytes, 0, false, false,
            GameVersion: string.Equals(item.Loader, "gamecore", StringComparison.OrdinalIgnoreCase) ? item.MinecraftVersion : null,
            Loader: string.Equals(item.Loader, "gamecore", StringComparison.OrdinalIgnoreCase)
                ? string.IsNullOrWhiteSpace(item.SelectedLoader) ? LoaderType.Vanilla.ToString() : item.SelectedLoader
                : null));
        var lease = reservation?.Transfer();
        _ = Task.Run(() => RunInstallAsync(taskId, request, taskControl, request.MinecraftRoot!, lease));
    }

    public DownloadQueueSnapshot GetQueueSnapshot()
    {
        var now = Environment.TickCount64;
        var files = 0;
        var connections = 0;
        double speed = 0;
        foreach (var pair in _activeDownloads)
        {
            var sample = pair.Value.Snapshot(now);
            files += sample.RemainingFiles;
            connections += sample.Connections;
            speed += sample.BytesPerSecond;
        }
        return new(files, connections, speed);
    }

    public Task<bool> CancelTaskAsync(Guid taskId)
    {
        if (!_activeDownloads.TryGetValue(taskId, out var taskControl))
            return Task.FromResult(false);
        return Task.FromResult(taskControl.Cancel(_queue.Writer));
    }

    public Task<bool> SetTaskPausedAsync(Guid taskId, bool paused)
    {
        if (!_activeDownloads.TryGetValue(taskId, out var taskControl))
            return Task.FromResult(false);
        return Task.FromResult(taskControl.SetPaused(paused, _queue.Writer));
    }

    private void ReportProgress(DownloadTaskProgress progress)
    {
        if (_activeDownloads.TryGetValue(progress.TaskId, out var taskControl))
            taskControl.Publish(progress, _queue.Writer);
    }

    private static bool IsPausableResource(ResourceSearchItem item) => true;

    public async Task<bool> DeleteTaskAsync(Guid taskId)
    {
        var cancellationRequested = await CancelTaskAsync(taskId).ConfigureAwait(false);
        if (!cancellationRequested && _activeDownloads.TryGetValue(taskId, out var control) && control.IsCommitting)
            return false;
        return await Task.Run(() =>
        {
            lock (_journalGate)
            {
                var known = _requests.ContainsKey(taskId) || LauncherStore.Exists(JournalPath(taskId));
                Forget(taskId);
                _requests.TryRemove(taskId, out _);
                return known || cancellationRequested;
            }
        }).ConfigureAwait(false);
    }

    public async Task<Guid?> RetryTaskAsync(Guid taskId, CancellationToken ct = default)
    {
        if (_activeDownloads.TryGetValue(taskId, out var previous) && !previous.IsTerminal)
            return null;
        if (!_requests.TryGetValue(taskId, out var request))
        {
            var json = await Task.Run(() => LauncherStore.Read(JournalPath(taskId)), ct).ConfigureAwait(false);
            if (json is null || RestoreRequest(json) is not { } entry) return null;
            request = entry.Request;
        }
        return await EnqueueAsync(request, ct, taskId).ConfigureAwait(false);
    }

    private async Task RunInstallAsync(
        Guid taskId,
        DownloadRequest request,
        DownloadTaskControl taskControl,
        string minecraftRoot,
        GameInstallWorkspace.PathLease? reservation)
    {
        var ct = taskControl.Token;
        var (item, targetInstanceId, targetWorldDirectory, manual, destination) = request;
        string? partialFile = null;
        string? cachedArchive = null;
        DownloadTaskProgress? result = null;
        Action? verifyDestination = null;

        async Task BeginCommitAsync(CancellationToken token)
        {
            do
            {
                await taskControl.WaitIfPausedAsync(token).ConfigureAwait(false);
                if (request.Target is { } target)
                    await CheckDownloadTargetAsync(target.Id, target, targetWorldDirectory, token).ConfigureAwait(false);
                if (request.RequiresRegisteredRoot)
                    CheckRegisteredRoot(request, (await _settings.GetAsync(token).ConfigureAwait(false)).Download);
                verifyDestination?.Invoke();
            } while (!taskControl.TryCommit(token, _queue.Writer));
        }
        var taskTitle = item.Title;
        var isGameCore = string.Equals(item.Loader, "gamecore", StringComparison.OrdinalIgnoreCase);
        var gameCoreLoader = isGameCore
            ? string.IsNullOrWhiteSpace(item.SelectedLoader) ? LoaderType.Vanilla.ToString() : item.SelectedLoader
            : null;
        try
        {
            using var lease = reservation;
            ct.ThrowIfCancellationRequested();
            await taskControl.WaitIfPausedAsync(ct).ConfigureAwait(false);

            var transferSettings = await _settings.GetAsync(ct).ConfigureAwait(false);
            using var scope = new InstallTransferScope(taskControl.WaitIfPausedAsync, _bandwidthLimiter,
                transferSettings.Download.BandwidthLimitKbps) { Metrics = taskControl.Metrics, BeforeCommit = BeginCommitAsync };
            CheckRegisteredRoot(request, transferSettings.Download);
            async Task ImportPackAsync(string archivePath, string? overrideName, int start)
            {
                var initial = new DownloadTaskProgress(taskId, item.Title, "正在识别整合包…", start, 100, 0, false, false) { IsStageProgress = true };
                var progress = new InstallationProgress(initial, ReportProgress, start);
                scope.BytesReceived = progress.Received;
                ReportProgress(initial);
                var project = request.LocalPack is null && item.Source is "Modrinth" or "CurseForge"
                    ? ModpackProject.From(item.Source, item.Id, item.DisplayTitle) : null;
                var imported = await _content.InstallModpackAsync(archivePath, overrideName, progress, ct, minecraftRoot, project, item.SelectedFileId).ConfigureAwait(false);
                result = new(taskId, item.Title, "整合包安装完成", 100, 100, 0, true, false,
                    GameVersion: imported.GameVersion, InstalledInstanceId: imported.Id);
            }

            if (request.Modification is { } change)
            {
                var initial = new DownloadTaskProgress(taskId, taskTitle, "检查现有版本…", 0, 100, 0, false, false,
                    GameVersion: change.GameVersion, Loader: gameCoreLoader) { IsInstanceEdit = true, IsStageProgress = true };
                var progress = new InstallationProgress(initial, ReportProgress);
                scope.BytesReceived = progress.Received;
                ReportProgress(initial);
                await _content.ModifyReservedAsync(change, lease!, progress, ct).ConfigureAwait(false);
                result = new DownloadTaskProgress(taskId, taskTitle, change.Reinstall ? "重装完成" : "修改完成", 100, 100,
                    0, true, false, GameVersion: change.GameVersion, Loader: gameCoreLoader, InstalledInstanceId: change.Original.Id)
                    { IsInstanceEdit = true };
                return;
            }

            if (request.Preview is { } preview)
            {
                await ImportPackAsync(preview.Path, item.CustomInstanceName ?? (request.LocalPack is null ? item.Title : null), 0).ConfigureAwait(false);
                return;
            }
            if (request.LocalPack is { } localPack)
            {
                await ImportPackAsync(localPack, item.CustomInstanceName, 0).ConfigureAwait(false);
                return;
            }
            if (manual is not null && destination is not null)
            {
                using var manualFile = InstallTransferScope.TrackFiles(1);
                var timer = Stopwatch.StartNew();
                long received = 0, finalLength = 0;
                scope.BytesReceived = delta => received += delta;
                await _content.SaveManualDownloadAsync(manual, destination, new InlineProgress(p =>
                {
                    finalLength = p.Completed;
                    ReportProgress(new DownloadTaskProgress(taskId, item.Title, p.Message ?? p.Stage,
                        p.Completed, p.Total, received / Math.Max(0.25, timer.Elapsed.TotalSeconds), false, false));
                }), ct).ConfigureAwait(false);
                result = new DownloadTaskProgress(taskId, item.Title, "已保存", finalLength, finalLength, 0, true, false, IsSaveOnly: true);
                return;
            }
            if (isGameCore)
            {
                var loaderType = ParseGameCoreLoader(item.SelectedLoader);
                gameCoreLoader = loaderType.ToString();
                var loaderLabel = loaderType == LoaderType.Vanilla ? "原版" : loaderType.ToString();
                taskTitle = loaderType == LoaderType.Vanilla ? item.Title : $"{item.Title} + {loaderLabel}";
                var initial = new DownloadTaskProgress(taskId, taskTitle, "准备游戏版本", 0, 100, 0, false, false,
                    GameVersion: item.MinecraftVersion, Loader: gameCoreLoader) { IsStageProgress = true };
                ReportProgress(initial);
                using var workspace = GameInstallWorkspace.CreateReserved(minecraftRoot, GameInstallName(item), item.MinecraftVersion, lease!);
                var progress = new InstallationProgress(initial, ReportProgress);
                scope.BytesReceived = progress.Received;
                void PublishGameProgress(string stage, double percentage) => progress.Update(stage, percentage);
                var loaderProgress = new InlineProgress(p => PublishGameProgress(p.Message ?? p.Stage, InstallationProgress.LoaderPercent(p)));

                var loaders = await _gameCoreInstallService.InstallStagedAsync(
                    workspace, item.MinecraftVersion, loaderType, item.SelectedLoaderVersion,
                    (completed, total, fileName) =>
                    {
                        if (completed <= 0) return;
                        var stage = $"下载游戏文件（已处理 {completed} 项）";
                        if (!string.IsNullOrWhiteSpace(fileName)) stage += $"，已完成 {fileName}";
                        PublishGameProgress(stage, 5 + Math.Min(78, 78d * completed / Math.Max(1, total)));
                    },
                    loaderProgress, taskControl.WaitIfPausedAsync, progress.Received, ct).ConfigureAwait(false);

                ct.ThrowIfCancellationRequested();
                await taskControl.WaitIfPausedAsync(ct).ConfigureAwait(false);
                var inst = workspace.Instance;
                var optiVersion = item.AdditionalOptiFineVersion;
                if (!string.IsNullOrWhiteSpace(item.SecondaryLoader))
                {
                    var secondary = ParseGameCoreLoader(item.SecondaryLoader);
                    await taskControl.WaitIfPausedAsync(ct).ConfigureAwait(false);
                    if (secondary == LoaderType.OptiFine && (item.InstallOptiFineAsMod || loaderType != LoaderType.Vanilla))
                        optiVersion = item.SecondaryLoaderVersion ?? "latest";
                    else if (secondary != LoaderType.Vanilla && secondary != loaderType)
                    {
                        PublishGameProgress($"正在安装附加组件 {secondary}…", 95);
                        var installed = await _content.InstallLoaderInDirectoryAsync(
                            workspace.RuntimeDirectory, item.MinecraftVersion, secondary, item.SecondaryLoaderVersion ?? "latest",
                            loaderProgress, ct).ConfigureAwait(false);
                        loaders = loaders.Add(installed);
                    }
                }
                if (!string.IsNullOrWhiteSpace(optiVersion) && loaderType != LoaderType.OptiFine)
                {
                    await taskControl.WaitIfPausedAsync(ct).ConfigureAwait(false);
                    if (string.Equals(optiVersion, "latest", StringComparison.OrdinalIgnoreCase))
                    {
                        var versions = await _content.GetLoaderVersionsAsync(LoaderType.OptiFine, item.MinecraftVersion, ct).ConfigureAwait(false);
                        optiVersion = versions.FirstOrDefault() ?? throw new InvalidDataException("未找到兼容的 OptiFine 版本。");
                    }
                    PublishGameProgress("正在安装 OptiFine…", 95);
                    await _content.InstallOptiFineAsModAsync(inst.Directory, item.MinecraftVersion, optiVersion, ct,
                        useLiteLoaderSubfolder: loaders.Any(l => l.Type == LoaderType.LiteLoader)).ConfigureAwait(false);
                    loaders = loaders.Add(new LoaderInfo(LoaderType.OptiFine, optiVersion));
                }
                inst = inst with { Loaders = loaders };

                if (!item.CompanionMods.IsDefaultOrEmpty)
                {
                    using var companions = InstallTransferScope.TrackFiles(item.CompanionMods.Length);
                    foreach (var comp in item.CompanionMods)
                    {
                        await taskControl.WaitIfPausedAsync(ct).ConfigureAwait(false);
                        if (string.IsNullOrWhiteSpace(comp.DownloadUrl) || string.IsNullOrWhiteSpace(comp.FileName))
                            throw new InvalidDataException($"附加模组 {comp.DisplayName} 缺少下载链接或文件名。");
                        PublishGameProgress($"正在安装 {comp.DisplayName}…", 96);
                        await _content.DownloadModFileToInstanceAsync(inst.Directory, comp.DownloadUrl, comp.FileName, ct, comp.Sha1, comp.Size).ConfigureAwait(false);
                        companions?.Completed();
                    }
                }
                else if (!string.IsNullOrWhiteSpace(item.FabricApiDownloadUrl) && !string.IsNullOrWhiteSpace(item.FabricApiFileName))
                {
                    await taskControl.WaitIfPausedAsync(ct).ConfigureAwait(false);
                    PublishGameProgress("正在安装 Fabric API…", 96);
                    await _content.DownloadModFileToInstanceAsync(inst.Directory, item.FabricApiDownloadUrl, item.FabricApiFileName, ct).ConfigureAwait(false);
                }

                await taskControl.WaitIfPausedAsync(ct).ConfigureAwait(false);
                PublishGameProgress("正在生成启动配置…", 98);
                await InstanceContentService.WriteVersionProfileAsync(workspace.RuntimeDirectory, inst, requireBase: true, ct).ConfigureAwait(false);
                await taskControl.WaitIfPausedAsync(ct).ConfigureAwait(false);
                workspace.PublishLibraries(ct);
                await BeginCommitAsync(ct).ConfigureAwait(false);
                var withMods = !item.CompanionMods.IsDefaultOrEmpty || item.FabricApiDownloadUrl is not null || optiVersion is not null;
                var installedInstance = await _instances.CommitInstallationAsync(inst, workspace.TargetDirectory,
                    forceIsolation: withMods || loaderType == LoaderType.LabyMod, ct).ConfigureAwait(false);
                workspace.Dispose();
                result = new DownloadTaskProgress(taskId, taskTitle, $"{inst.Name} 安装完成", 100, 100, 0, true, false,
                    GameVersion: item.MinecraftVersion, Loader: gameCoreLoader, InstalledInstanceId: installedInstance.Id);
                return;
            }

            using var resourceFile = InstallTransferScope.TrackFiles(1);
            ReportProgress(new DownloadTaskProgress(taskId, item.Title, "正在解析下载地址", 0, item.SizeBytes ?? 100, 0, false, false));
            var downloadUrl = item.DownloadUrl;
            var fileName = string.IsNullOrWhiteSpace(item.SelectedFileName) ? $"{item.Id}.jar" : item.SelectedFileName;
            var targetMcVer = item.MinecraftVersion;
            using var targetUse = request.Target is null ? null : _instances.UseForDownload(request.Target.Id);
            var targetInst = request.Target;
            using var ownership = targetInst == null ? null : GamePathGuard.ForContent(targetInst);
            if (targetInst is not null)
            {
                targetInst = await CheckDownloadTargetAsync(targetInst.Id, targetInst, targetWorldDirectory, ct).ConfigureAwait(false);
                if (item.Loader == "mod") InstanceContentService.RequireNoModTrial(targetInst);
                targetMcVer = targetInst.GameVersion;
            }

            if (string.IsNullOrWhiteSpace(downloadUrl) && item.Source is "Modrinth" or "CurseForge")
            {
                var files = await GetFilesAsync(item, targetMcVer, item.SelectedLoader, ct).ConfigureAwait(false);
                var resolved = ResourceDownloadPolicy.Latest(item, files, targetInst, item.SelectedFileId)
                    ?? throw new InvalidOperationException($"没有找到兼容的 {item.Source} 文件。");
                downloadUrl = resolved.DownloadUrl;
                fileName = resolved.FileName;
                item = ResourceDownloadPolicy.SelectFile(item, resolved, item.SelectedLoader);
            }

            var isCustom = item.Loader == "custom" && destination is not null;
            if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out var fileUri)
                || (isCustom ? fileUri.Scheme is not ("http" or "https") && !fileUri.IsUnc : fileUri.Scheme != Uri.UriSchemeHttps))
                throw new InvalidOperationException("未能从社区源解析到该资源的有效 HTTPS 下载地址。");

            var saveOnly = destination is not null;
            fileName = saveOnly ? Path.GetFileName(destination!) : request.ResourcePath is { } chosenPath
                ? Path.GetFileName(chosenPath) : ResourceDownloadPolicy.FormatName(item, fileName, transferSettings.Download.FileNameFormat);
            if (string.IsNullOrWhiteSpace(fileName) || fileName is "." or ".."
                || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidDataException("资源返回的文件名无效。");

            var isModpack = !saveOnly && (string.Equals(item.Loader, "modpack", StringComparison.OrdinalIgnoreCase)
                || fileName.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase));
            var isWorld = !saveOnly && string.Equals(item.Loader, "world", StringComparison.OrdinalIgnoreCase);

            string targetDir;
            if (saveOnly)
            {
                if (File.Exists(destination) || Directory.Exists(destination))
                    throw new IOException("目标文件已存在，请更改文件名或保存目录。");
                targetDir = Path.GetDirectoryName(destination!)!;
            }
            else if (isModpack || isWorld)
            {
                NexoPaths.EnsureAll();
                targetDir = NexoPaths.CacheDirectory;
            }
            else if (targetInst is not null)
            {
                targetDir = ResourceDirectory(targetInst, item.Loader, targetWorldDirectory);
            }
            else
            {
                NexoPaths.EnsureAll();
                targetDir = NexoPaths.CacheDirectory;
            }
            var gameFile = targetInst is not null && !isModpack && !isWorld;
            if (gameFile) CheckResourceDirectory(targetInst!, targetDir);
            Directory.CreateDirectory(targetDir);

            // A remote pack/world is only an input to the importer. Never share a mutable file by display name.
            var transient = isModpack || (isWorld && (targetInst is not null || request.WorldOutputFolder is not null));
            var targetFile = Path.Combine(targetDir, transient ? $"nexo-{taskId:N}{Path.GetExtension(fileName)}" : fileName);
            if (request.ResourcePath is { } expected && !MinecraftFolders.Comparer.Equals(expected, targetFile))
                throw new IOException("目标位置已变更，请重新选择安装位置。");
            using var destinationLease = gameFile && lease is null ? GameInstallWorkspace.ReservePath(targetFile, targetInst) : null;
            var originalFile = gameFile ? TargetStamp(targetFile) : null;
            if (request.ResourcePath is not null && request.OriginalFile != originalFile)
                throw new IOException("排队期间目标文件已更改，已保留本地文件。");
            void ReportTransfer(string stage, long done, long? total, double speed)
            {
                if (transient)
                    ReportProgress(new(taskId, item.Title, stage, total is > 0 ? (long)(done / (double)total * 30) : 0,
                        100, speed, false, false) { IsStageProgress = true });
                else
                    ReportProgress(new(taskId, item.Title, stage, done, total, speed, false, false));
            }
            // Stage outside saves and mods so a world can move while a datapack is in flight.
            partialFile = gameFile
                ? Path.Combine(targetInst!.GameDirectory, ".nexo-" + taskId.ToString("N") + ".tmp")
                : saveOnly
                ? Path.Combine(targetDir, ".nexo-" + taskId.ToString("N") + ".tmp")
                : targetFile + ".tmp-" + taskId.ToString("N");
            if (isCustom && fileUri.IsUnc)
            {
                await using var shared = new FileStream(fileUri.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
                var length = shared.Length;
                long copied = 0;
                var clock = Stopwatch.StartNew();
                await using (var output = new FileStream(partialFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                    await InstallTransferScope.CopyResponseAsync(shared, output, ct, n =>
                    {
                        copied += n;
                        ReportProgress(new(taskId, item.Title, "复制共享文件", copied, length,
                            copied / Math.Max(0.25, clock.Elapsed.TotalSeconds), false, false));
                    }).ConfigureAwait(false);
                if (copied != length) throw new IOException("共享文件复制不完整。");
                await BeginCommitAsync(ct).ConfigureAwait(false);
                File.Move(partialFile, targetFile);
                partialFile = null;
                result = new(taskId, item.Title, "已保存", copied, copied, 0, true, false, IsSaveOnly: true);
                return;
            }
            // The shared client follows proxy changes and keeps its connection pools warm.
            var transferClient = _http;
            var connections = _launcherFactory.Connections(transferSettings.Download);
            var transferUris = isCustom ? new List<(Uri Uri, bool IsMirror)> { (fileUri, false) }
                : DownloadNetworkPolicy.FileCandidates(fileUri, transferSettings.Download);

            var resume = item.Sha1 is { Length:40 } digest && digest.All(char.IsAsciiHexDigit) &&
                item.SizeBytes is >= AdaptiveRangeDownloader.MinSegmentedBytes ? VerifiedSegments.TryCreate(digest, item.SizeBytes.Value) : null;
            Exception? transferError = null;
            var transferCompleted = false;
            if (transferUris.Count == 0) throw new IOException("当前仅使用官方源，缺少此文件的官方下载地址。");
            var attempts = Math.Max(3, transferUris.Count);
            for (var attempt = 1; attempt <= attempts && !transferCompleted; attempt++)
            {
                var candidateUri = transferUris[(attempt - 1) % transferUris.Count].Uri;
                try
                {
                    await taskControl.WaitIfPausedAsync(ct).ConfigureAwait(false);
                    if (File.Exists(partialFile)) File.Delete(partialFile);

                    // PCL-style adaptive segmented Range download for files >= 4 MiB
                    if (item.SizeBytes is >= AdaptiveRangeDownloader.MinSegmentedBytes)
                    {
                        var rangedOk = await AdaptiveRangeDownloader.TryDownloadAsync(
                            transferClient,
                            candidateUri,
                            partialFile,
                            item.SizeBytes.Value,
                            taskControl.WaitIfPausedAsync,
                            _bandwidthLimiter,
                            transferSettings.Download.BandwidthLimitKbps,
                            (doneBytes, totalBytes, speed) => ReportTransfer(
                                attempt == 1 ? "下载中" : $"重试下载（第 {attempt} 次）", doneBytes, totalBytes, speed),
                            ct, Math.Min(transferSettings.Download.FileConnectionLimit, transferSettings.Download.MaxConcurrentThreads),
                            transferSettings.Download.HttpMode, isCustom, connections, resume:resume).ConfigureAwait(false);
                        if (rangedOk)
                        {
                            try { await VerifyResourceFileAsync(partialFile, item, ct).ConfigureAwait(false); }
                            catch (InvalidDataException) { resume?.Clear(); throw; }
                            transferCompleted = true;
                            continue;
                        }
                        if (File.Exists(partialFile)) File.Delete(partialFile);
                    }

                    using var slot = await TransferSlot.AcquireAsync(connections, taskControl.WaitIfPausedAsync, ct).ConfigureAwait(false);
                    using var req = new HttpRequestMessage(HttpMethod.Get, candidateUri);
                    if (isCustom) req.Options.Set(DownloadNetworkPolicy.DirectAddress, true);
                    DownloadNetworkPolicy.ApplyHttpVersion(req, transferSettings.Download.HttpMode,
                        smallOrBatch: item.SizeBytes is > 0 and < AdaptiveRangeDownloader.MinSegmentedBytes);
                    req.Headers.UserAgent.ParseAdd(LauncherRelease.UserAgent);
                    using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    headerCts.CancelAfter(TimeSpan.FromSeconds(30));
                    using var resp = await transferClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token).ConfigureAwait(false);
                    resp.EnsureSuccessStatusCode();
                    var total = resp.Content.Headers.ContentLength;
                    if (item.SelectedFileId is not null && item.SizeBytes is > 0)
                    {
                        if (total.HasValue && total != item.SizeBytes) throw new InvalidDataException("文件大小与所选版本不符。");
                        total = item.SizeBytes;
                    }
                    await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using var controlled = new TaskControlledHttpHandler.TaskControlledReadStream(src, ct, slot.WaitAsync,
                        null, _bandwidthLimiter, transferSettings.Download.BandwidthLimitKbps);
                    await using var dst = new FileStream(partialFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
                    long done = 0, lastReportedBytes = 0, lastReportedAtMs = 0;
                    var sw = Stopwatch.StartNew();
                    void Received(long count)
                    {
                        done += count;
                        var elapsedMs = sw.ElapsedMilliseconds;
                        if (done - lastReportedBytes < 256 * 1024 && elapsedMs - lastReportedAtMs < 200 && done != total) return;
                        var speed = sw.Elapsed.TotalSeconds > 0.05 ? done / sw.Elapsed.TotalSeconds : 0;
                        ReportTransfer(attempt == 1 ? "下载中" : $"重试下载（第 {attempt} 次）", done, total, speed);
                        lastReportedBytes = done;
                        lastReportedAtMs = elapsedMs;
                    }
                    await VerifiedTransfer.CopyAsync(controlled, dst, total, item.Sha1, ct, Received).ConfigureAwait(false);
                    transferCompleted = true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (attempt < attempts)
                {
                    transferError = ex;
                    await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(300, 500 + attempt * 300)), ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    transferError = ex;
                }
            }
            if (transferCompleted) resume?.Clear();
            if (!transferCompleted) throw new IOException(transferError is InvalidDataException
                ? $"文件校验失败，已尝试 {attempts} 次。{transferError.Message}" : $"下载文件失败，已尝试 {attempts} 次。", transferError);
            await taskControl.WaitIfPausedAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var fileLength = new FileInfo(partialFile).Length;
            if (gameFile)
                verifyDestination = () =>
                {
                    CheckResourceDirectory(targetInst!, targetDir);
                    if (TargetStamp(targetFile) != originalFile)
                        throw new IOException("下载期间目标文件已更改，已保留本地文件。");
                };
            if (!transient) await BeginCommitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(partialFile, targetFile, overwrite: !saveOnly && !transient && (!gameFile || originalFile.HasValue));
            resourceFile?.Completed();
            if (transient) cachedArchive = targetFile;
            partialFile = null;
            if (saveOnly)
            {
                result = new(taskId, item.Title, "已保存", fileLength, fileLength, 0, true, false, IsSaveOnly: true);
                return;
            }

            if (isModpack)
            {
                await ImportPackAsync(targetFile, item.CustomInstanceName ?? item.Title, 30).ConfigureAwait(false);
                return;
            }
            if (isWorld && request.WorldOutputFolder is { } worldFolder)
            {
                ReportProgress(new(taskId, item.Title, "正在解压世界存档…", 90, 100, 0, false, false) { IsStageProgress = true });
                await InstanceContentService.ImportWorldToFolderAsync(worldFolder, targetFile, item.DisplayTitle, ct).ConfigureAwait(false);
                result = new(taskId, item.Title, "已保存", 100, 100, 0, true, false, IsSaveOnly: true);
                return;
            }
            if (isWorld && targetInst is not null)
            {
                await taskControl.WaitIfPausedAsync(ct).ConfigureAwait(false);
                ReportProgress(new DownloadTaskProgress(taskId, item.Title, "正在解压世界存档…", 90, 100, 0, false, false) { IsStageProgress = true });
                await CheckDownloadTargetAsync(targetInst.Id, targetInst, null, ct).ConfigureAwait(false);
                var savesRoot = Path.Combine(targetInst.GameDirectory, "saves");
                CheckResourceDirectory(targetInst, savesRoot);
                verifyDestination = () => CheckResourceDirectory(targetInst, savesRoot);
                await InstanceContentService.ImportWorldToFolderAsync(savesRoot, targetFile, item.DisplayTitle, ct).ConfigureAwait(false);
            }

            result = new DownloadTaskProgress(taskId, item.Title, "安装完成", 100, 100, 0, true, false);
        }
        catch (Exception ex) when (ct.IsCancellationRequested || ex is Nexo.Core.Contracts.Java.JavaInstallDeclinedException)
        {
            DeletePartialFile(partialFile);
            result = new DownloadTaskProgress(taskId, taskTitle, "下载已取消", 0, item.SizeBytes, 0,
                false, false, GameVersion: isGameCore ? item.MinecraftVersion : null, IsCancelled: true,
                Loader: gameCoreLoader);
        }
        catch (Exception ex)
        {
            DeletePartialFile(partialFile);
            result = new DownloadTaskProgress(taskId, taskTitle, "下载失败", 0, item.SizeBytes, 0, false, true,
                ex.Message, isGameCore ? item.MinecraftVersion : null, Loader: gameCoreLoader);
        }
        finally
        {
            request.Preview?.Dispose();
            DeletePartialFile(cachedArchive);
            // The UI can retry, rename or remove the version as soon as it sees the terminal event.
            // All leases, target handles and temporary files must already have been released.
            try
            {
                FinishJournal(taskId, request, taskControl, result);
            }
            catch (Exception ex) { Trace.TraceWarning("Download journal: {0}",ex.GetType().Name); }
            if (result is not null) ReportProgress(result);
            _activeDownloads.TryRemove(taskId, out _);
            taskControl.Dispose();
        }
    }

    internal static LoaderType ParseGameCoreLoader(string? loader)
    {
        if (string.IsNullOrWhiteSpace(loader)) return LoaderType.Vanilla;
        if (!Enum.TryParse<LoaderType>(loader, ignoreCase: true, out var type)
            || !Enum.IsDefined(type))
            throw new InvalidDataException($"不支持安装 {loader} 加载器。");
        return type;
    }

    private static async Task VerifyResourceFileAsync(string path, ResourceSearchItem item, CancellationToken ct)
    {
        var length = new FileInfo(path).Length;
        if (length <= 0 || (item.SelectedFileId is not null && item.SizeBytes is > 0 && length != item.SizeBytes.Value))
            throw new InvalidDataException("文件大小与所选版本不符。");
        if (string.IsNullOrWhiteSpace(item.Sha1)) return;
        await using var stream = File.OpenRead(path);
        var hash = Convert.ToHexString(await SHA1.HashDataAsync(stream, ct).ConfigureAwait(false));
        if (!hash.Equals(item.Sha1, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("文件内容与所选版本不符。");
    }

    private static void DeletePartialFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    private static IReadOnlyDictionary<string, string> LoadModTranslations()
    {
        try
        {
            var loaded = Storage.EmbeddedCatalog.Json<Dictionary<string, string>>(typeof(DownloadCenterService).Assembly,
                "mod-translations.json");
            return new Dictionary<string, string>(loaded, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static Task<ImmutableArray<ResourceSearchItem>> ApplyModTranslationsAsync(
        IEnumerable<ResourceSearchItem> items, bool preferChinese, CancellationToken ct)
    {
        if (!preferChinese) return Task.FromResult(items.ToImmutableArray());
        var translations = ModTranslations.Value;
        var result = ImmutableArray.CreateBuilder<ResourceSearchItem>();
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            var key = item.TranslationKey;
            if (!string.IsNullOrWhiteSpace(key) && translations.TryGetValue(key, out var translated))
                result.Add(item with { TranslatedTitle = translated });
            else
                result.Add(item);
        }
        return Task.FromResult(result.ToImmutable());
    }

    internal static string? GetModTranslationForTest(string slug) => GetModTranslation(slug);

    public static string? GetModTranslation(string? slug) =>
        !string.IsNullOrWhiteSpace(slug) && ModTranslations.Value.TryGetValue(slug, out var translated) ? translated : null;

    public async Task<ImmutableArray<ResourceFileVersion>> GetFilesAsync(
        ResourceSearchItem item,
        string? minecraftVersion = null,
        string? loader = null,
        CancellationToken ct = default)
    {
        if (string.Equals(item.Source, "CurseForge", StringComparison.OrdinalIgnoreCase))
        {
            var files = await GetCurseForgeFilesAsync(item.Id, minecraftVersion, loader, ct).ConfigureAwait(false);
            return files.IsEmpty && !string.IsNullOrWhiteSpace(minecraftVersion)
                ? await GetCurseForgeFilesAsync(item.Id, null, loader, ct).ConfigureAwait(false)
                : files;
        }
        if (string.Equals(item.Source, "Modrinth", StringComparison.OrdinalIgnoreCase))
        {
            var files = await GetModrinthFilesAsync(item.Id, minecraftVersion, loader, ct, requireProjectMatch: item.Loader == "modpack").ConfigureAwait(false);
            return files.IsEmpty && !string.IsNullOrWhiteSpace(minecraftVersion)
                ? await GetModrinthFilesAsync(item.Id, null, loader, ct, requireProjectMatch: item.Loader == "modpack").ConfigureAwait(false)
                : files;
        }
        return ImmutableArray<ResourceFileVersion>.Empty;
    }

    // A pack can list hundreds of bundled mods on every release. The pack
    // manager compares the actual archive or its local index, so retaining those
    // relations here duplicates most of the catalogue and slows switching sources.
    Task<ImmutableArray<ResourceFileVersion>> IDownloadCenterService.GetPackCatalogueAsync(ResourceSearchItem item, CancellationToken ct)
        => (item.Loader, item.Source) switch
        {
            ("modpack", "Modrinth") => GetModrinthFilesAsync(item.Id, null, null, ct, requireProjectMatch: true, catalogueOnly: true),
            ("modpack", "CurseForge") => GetCurseForgeFilesAsync(item.Id, null, null, ct, catalogueOnly: true),
            _ => throw new ArgumentException("请选择整合包。", nameof(item))
        };

    private async Task<ImmutableArray<ResourceFileVersion>> GetModrinthFilesAsync(
        string projectId, string? minecraftVersion, string? loader, CancellationToken ct, bool requireProjectMatch = false, bool catalogueOnly = false)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var versionQuery = new List<string> { "include_changelog=false" };
            if (!string.IsNullOrWhiteSpace(minecraftVersion))
                versionQuery.Add("game_versions=" + Uri.EscapeDataString(JsonSerializer.Serialize(new[] { minecraftVersion })));
            if (!string.IsNullOrWhiteSpace(loader))
                versionQuery.Add("loaders=" + Uri.EscapeDataString(JsonSerializer.Serialize(new[] { loader.ToLowerInvariant() })));
            using var req = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(projectId)}/version?{string.Join('&', versionQuery)}");
            req.Headers.UserAgent.ParseAdd(LauncherRelease.UserAgent);
            using var response = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var result = new List<ResourceFileVersion>();
            await foreach (var version in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(stream,
                cancellationToken: timeout.Token).ConfigureAwait(false))
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (version.ValueKind != JsonValueKind.Object) continue;
                if (requireProjectMatch && Field(version, "project_id") is { } owner && owner != projectId) continue;
                var gameVersions = version.TryGetProperty("game_versions", out var gv) && gv.ValueKind == JsonValueKind.Array
                    ? gv.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray()
                    : [];
                var loaders = version.TryGetProperty("loaders", out var ld) && ld.ValueKind == JsonValueKind.Array
                    ? ld.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray()
                    : [];
                if (!string.IsNullOrWhiteSpace(minecraftVersion) && !gameVersions.Contains(minecraftVersion, StringComparer.OrdinalIgnoreCase))
                    continue;
                if (!string.IsNullOrWhiteSpace(loader) && loaders.Length > 0
                    && !loaders.Contains(loader, StringComparer.OrdinalIgnoreCase))
                    continue;
                if (!version.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array) continue;
                var extras = new List<RelatedReference>();
                ImmutableArray<ResourceDependency> dependencies = catalogueOnly ? [] : ParseModrinthDependencies(version, extras);
                var supplemental = extras.Count == 0 ? ImmutableArray<RelatedReference>.Empty : extras.ToImmutableArray();
                var fileElements = files.EnumerateArray().ToArray();
                var hasPrimary = fileElements.Any(file => file.TryGetProperty("primary", out var primary) && primary.ValueKind == JsonValueKind.True);
                foreach (var file in fileElements)
                {
                    if (hasPrimary && (!file.TryGetProperty("primary", out var primary) || primary.ValueKind != JsonValueKind.True))
                        continue;
                    var name = file.TryGetProperty("filename", out var fn) ? fn.GetString() ?? "" : "";
                    var url = file.TryGetProperty("url", out var u) ? u.GetString() : null;
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url)) continue;
                    var size = file.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var bytes) ? bytes : 0;
                    var channel = version.TryGetProperty("version_type", out var vt) ? vt.GetString() ?? "release" : "release";
                    var versionNumber = version.TryGetProperty("version_number", out var vn) ? vn.GetString() ?? "" : "";
                    var display = version.TryGetProperty("name", out var dn) ? dn.GetString() ?? versionNumber : versionNumber;
                    result.Add(new ResourceFileVersion(
                        version.TryGetProperty("id", out var id) ? id.GetString() ?? name : name,
                        versionNumber,
                        display,
                        channel,
                        gameVersions.FirstOrDefault() ?? "",
                        loaders.FirstOrDefault() ?? "",
                        size,
                        name,
                        url,
                        dependencies,
                        gameVersions.ToImmutableArray(),
                        loaders.ToImmutableArray(),
                        file.TryGetProperty("hashes", out var hashes) && hashes.ValueKind == JsonValueKind.Object
                            && hashes.TryGetProperty("sha1", out var sha1) ? sha1.GetString() : null,
                        version.TryGetProperty("date_published", out var published) && published.ValueKind == JsonValueKind.String
                            && published.TryGetDateTimeOffset(out var date) ? date : null)
                    { AdditionalRelations = supplemental });
                }
            }
            return result.ToImmutableArray();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("获取 Modrinth 文件列表超时。");
        }
    }

    internal static ImmutableArray<ResourceDependency> ParseModrinthDependencies(JsonElement version, List<RelatedReference>? extras = null)
    {
        if (!version.TryGetProperty("dependencies", out var deps) || deps.ValueKind != JsonValueKind.Array)
            return [];
        var result = new List<ResourceDependency>();
        foreach (var dep in deps.EnumerateArray())
        {
            var kind = Field(dep, "dependency_type");
            if (kind is not ("required" or "optional") && (extras == null || kind is not ("incompatible" or "embedded"))) continue;
            var id = Field(dep, "project_id")?.Trim() ?? "";
            var versionId = Field(dep, "version_id")?.Trim();
            var name = Field(dep, "file_name")?.Trim();
            if (string.IsNullOrWhiteSpace(name)) name = id.Length > 0 ? id : versionId;
            if (string.IsNullOrWhiteSpace(name)) continue;
            var reference = new ResourceDependency(id, name, "Modrinth", kind == "required", versionId);
            if (kind is "incompatible" or "embedded")
                extras?.Add(new(reference, kind == "incompatible" ? ProjectRelationKind.Incompatible : ProjectRelationKind.Embedded));
            else result.Add(reference);
        }
        return result.ToImmutableArray();
    }

    private async Task<ImmutableArray<ResourceFileVersion>> GetCurseForgeFilesAsync(
        string projectId, string? minecraftVersion, string? loader, CancellationToken ct, bool catalogueOnly = false)
    {
        const int limit = 10000;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        var result = ImmutableArray.CreateBuilder<ResourceFileVersion>();
        var seen = new HashSet<int>();
        var offset = 0;
        while (offset < limit)
        {
            var url = $"https://mod.mcimirror.top/curseforge/v1/mods/{Uri.EscapeDataString(projectId)}/files?pageSize={limit}&index={offset}";
            if (!string.IsNullOrWhiteSpace(minecraftVersion)) url += "&gameVersion=" + Uri.EscapeDataString(minecraftVersion);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd(LauncherRelease.UserAgent);
            using var response = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(input, cancellationToken: timeout.Token).ConfigureAwait(false);
            var root = doc.RootElement;
            var data = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var d) ? d : root;
            if (data.ValueKind != JsonValueKind.Array) throw new InvalidDataException("CurseForge 文件列表格式无效。");
            var before = seen.Count;
            foreach (var file in data.EnumerateArray())
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (Field(file, "modId") is { } owner && owner != projectId) continue;
                if (!file.TryGetProperty("id", out var idEl) || !int.TryParse(idEl.ToString(), out var id)
                    || id <= 0 || !seen.Add(id)) continue;
                var versions = file.TryGetProperty("gameVersions", out var gv) && gv.ValueKind == JsonValueKind.Array
                    ? gv.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
                    : [];
                if (!string.IsNullOrWhiteSpace(minecraftVersion)
                    && !versions.Contains(minecraftVersion, StringComparer.OrdinalIgnoreCase)) continue;
                var fileName = file.TryGetProperty("fileName", out var fn) ? fn.GetString() : null;
                if (string.IsNullOrWhiteSpace(fileName) || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) continue;
                var urlValue = file.TryGetProperty("downloadUrl", out var du) ? du.GetString() : null;
                if (string.IsNullOrWhiteSpace(urlValue))
                    urlValue = InstanceContentService.BuildCurseForgeCdnFallbackUrl(id, fileName);
                var rawLoader = file.TryGetProperty("modLoaderType", out var ml) ? ml.ToString() : "";
                var loaderName = rawLoader switch
                {
                    "1" => "Forge", "3" => "LiteLoader", "4" => "Fabric", "5" => "Quilt", "6" => "NeoForge",
                    _ => IsLoaderTag(rawLoader) ? rawLoader : ""
                };
                var supportedLoaders = versions.Append(loaderName).Where(IsLoaderTag)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToImmutableArray();
                if (!string.IsNullOrWhiteSpace(loader) && !supportedLoaders.Contains(loader, StringComparer.OrdinalIgnoreCase)) continue;
                var extras = new List<RelatedReference>();
                ImmutableArray<ResourceDependency> deps = catalogueOnly ? [] : ParseCurseForgeDependencies(file, extras);
                var releaseType = file.TryGetProperty("releaseType", out var rt) && rt.TryGetInt32(out var rti)
                    ? rti switch { 2 => "beta", 3 => "alpha", _ => "release" } : "release";
                var size = file.TryGetProperty("fileLength", out var fl) && fl.TryGetInt64(out var len) ? len : 0;
                var display = file.TryGetProperty("displayName", out var dn) ? dn.GetString() ?? fileName : fileName;
                var supported = versions.Where(IsMinecraftVersionTag).ToImmutableArray();
                string? sha1 = null;
                if (file.TryGetProperty("hashes", out var hashes) && hashes.ValueKind == JsonValueKind.Array)
                    foreach (var hash in hashes.EnumerateArray())
                        if (hash.TryGetProperty("algo", out var algo) && algo.ToString() == "1" && hash.TryGetProperty("value", out var value))
                            sha1 = value.GetString();
                result.Add(new ResourceFileVersion(id.ToString(), display, display, releaseType,
                    supported.FirstOrDefault() ?? minecraftVersion ?? "", supportedLoaders.FirstOrDefault() ?? "", size,
                    fileName, urlValue, deps, supported, supportedLoaders, sha1,
                    file.TryGetProperty("fileDate", out var published) && published.ValueKind == JsonValueKind.String
                        && published.TryGetDateTimeOffset(out var date) ? date : null)
                { AdditionalRelations = extras.Count == 0 ? [] : [.. extras] });
            }

            // Some proxies cap the page even when the requested size covers the catalogue.
            offset += data.GetArrayLength();
            if (seen.Count == before || root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("pagination", out var paging) || paging.ValueKind != JsonValueKind.Object
                || !paging.TryGetProperty("totalCount", out var count) || !count.TryGetInt32(out var total) || offset >= total) break;
        }
        return result.ToImmutable();
    }

    private static bool IsMinecraftVersionTag(string value) =>
        value.Length >= 3 && char.IsAsciiDigit(value[0]) && value.Contains('.');

    private static bool IsLoaderTag(string value) =>
        value.Contains("fabric", StringComparison.OrdinalIgnoreCase)
        || value.Contains("forge", StringComparison.OrdinalIgnoreCase)
        || value.Contains("quilt", StringComparison.OrdinalIgnoreCase)
        || value.Contains("liteloader", StringComparison.OrdinalIgnoreCase)
        || value.Contains("neoforge", StringComparison.OrdinalIgnoreCase);

    internal static ImmutableArray<ResourceDependency> ParseCurseForgeDependencies(JsonElement file, List<RelatedReference>? extras = null)
    {
        if (!file.TryGetProperty("dependencies", out var deps) || deps.ValueKind != JsonValueKind.Array)
            return [];
        var result = new List<ResourceDependency>();
        foreach (var dep in deps.EnumerateArray())
        {
            var id = dep.TryGetProperty("modId", out var mid) ? mid.ToString() : null;
            if (string.IsNullOrWhiteSpace(id)) continue;
            var relation = dep.TryGetProperty("relationType", out var rel) && rel.TryGetInt32(out var r) ? r : 2;
            if (relation is 1 or 5)
                extras?.Add(new(new(id, id, "CurseForge", false),
                    relation == 5 ? ProjectRelationKind.Incompatible : ProjectRelationKind.Embedded));
            if (relation is not (2 or 3)) continue;
            result.Add(new ResourceDependency(id, id, "CurseForge", relation == 3));
        }
        return result.ToImmutableArray();
    }

    public async Task<ImmutableArray<DownloadSourceInfo>> GetSourcesAsync(bool runSpeedTest = false, CancellationToken ct = default)
    {
        var cfg = await _settings.GetAsync(ct).ConfigureAwait(false);
        var pinned = cfg.Download.PinnedSourceId;
        ct.ThrowIfCancellationRequested();
        var probes = Sources.Select(async source =>
        {
            int? ping = null;
            var healthy = true;
            if (runSpeedTest)
            {
                var started = Stopwatch.GetTimestamp();
                try
                {
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    budget.CancelAfter(TimeSpan.FromSeconds(4));
                    async Task<HttpResponseMessage> ProbeAsync(HttpMethod method)
                    {
                        using var request = new HttpRequestMessage(method, source.ProbeUrl);
                        request.Options.Set(DownloadNetworkPolicy.DirectAddress, true);
                        DownloadNetworkPolicy.ApplyHttpVersion(request, cfg.Download.HttpMode, true);
                        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
                    }

                    using var head = await ProbeAsync(HttpMethod.Head).ConfigureAwait(false);
                    using var fallback = (int)head.StatusCode is 403 or 405 or 501
                        ? await ProbeAsync(HttpMethod.Get).ConfigureAwait(false) : null;
                    var response = fallback ?? head;
                    healthy = response.IsSuccessStatusCode && response.StatusCode != System.Net.HttpStatusCode.NoContent
                        && !string.Equals(response.Content.Headers.ContentType?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase);
                    if (healthy) ping = Math.Max(1, (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or IOException)
                {
                    healthy = false;
                }
            }
            return new DownloadSourceInfo(source.Id, source.Name, source.BaseUrl, ping, healthy,
                string.Equals(pinned, source.Id, StringComparison.OrdinalIgnoreCase));
        });
        return [.. await Task.WhenAll(probes).ConfigureAwait(false)];
    }

    public async Task SetPinnedSourceAsync(string? sourceId, CancellationToken ct = default)
    {
        if (sourceId is not (null or "official" or "bmclapi" or "modrinth"))
            throw new ArgumentException("下载源无效。", nameof(sourceId));
        var strategy = sourceId is null ? "Auto" : "Pin";
        await _settings.UpdateAsync(cfg => cfg with
        {
            Download = cfg.Download with
            {
                SourceStrategy = strategy, PinnedSourceId = sourceId,
                FileSource = sourceId switch { "official" => 2, "bmclapi" => 0, null => 1, _ => cfg.Download.FileSource },
                VersionListSource = sourceId switch { "official" => 2, "bmclapi" => 0, null => 1, _ => cfg.Download.VersionListSource },
                CommunitySource = sourceId == "modrinth" ? 2 : sourceId is null ? 0 : cfg.Download.CommunitySource
            }
        }, ct).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<DownloadTaskProgress> WatchQueueAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var p in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            yield return p;
    }
}
