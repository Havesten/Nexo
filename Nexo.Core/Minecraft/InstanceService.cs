using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using CmlLib.Core;
using CmlLib.Core.Auth;
using CmlLib.Core.ProcessBuilder;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Accounts;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Java;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Contracts.Launcher;
using Nexo.Core.Java;
using Nexo.Core.Download;
using Nexo.Core.Storage;

namespace Nexo.Core.Minecraft;

public sealed partial class InstanceService : IInstanceService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IVersionSetupService _setups;
    private readonly IGlobalSettingsService _globalSettings;
    private readonly IJavaManagerService _java;
    private readonly IGameAuthenticationService _accounts;
    private readonly IDiagnosticsService _diag;
    private readonly MinecraftLauncherFactory _launcherFactory;
    private readonly HttpClient? _http;
    private readonly GlobalBandwidthLimiter _libraryLimiter;

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Dictionary<string, (DateTime Timestamp, long Length, VersionProfile Profile)> _profileCache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<GameProcessInfo> _processEvents = Channel.CreateUnbounded<GameProcessInfo>();
    private readonly Channel<GameLogEntry> _gameLogs = Channel.CreateBounded<GameLogEntry>(new BoundedChannelOptions(4096) { FullMode = BoundedChannelFullMode.DropOldest });
    private List<GameInstance>? _instances;

    public InstanceService(
        IVersionSetupService setups,
        IGlobalSettingsService globalSettings,
        IJavaManagerService java,
        IGameAuthenticationService accounts,
        IDiagnosticsService diag,
        MinecraftLauncherFactory? launcherFactory = null, [Microsoft.Extensions.DependencyInjection.FromKeyedServices("resources")] HttpClient? http = null, GlobalBandwidthLimiter? limiter = null)
    {
        _setups = setups;
        _globalSettings = globalSettings;
        _java = java;
        _accounts = accounts;
        _diag = diag;
        _launcherFactory = launcherFactory ?? new MinecraftLauncherFactory();
        _http = http;
        _libraryLimiter = limiter ?? new GlobalBandwidthLimiter();
    }

    public async Task<ImmutableArray<GameInstance>> QueryAsync(InstanceQuery query, CancellationToken ct = default)
    {
        var started = Stopwatch.GetTimestamp();
        GameInstance[] items;
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedUnlockedAsync(ct, scan: true, scanDirectory: query.MinecraftDirectory).ConfigureAwait(false);
            IEnumerable<GameInstance> seq = _instances!.Where(x => !_installingVersions.Contains(x.Id));
            if (!string.IsNullOrWhiteSpace(query.MinecraftDirectory))
            {
                var root = NexoPaths.NormalizeMinecraftRoot(query.MinecraftDirectory);
                var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
                seq = seq.Where(x => x.MinecraftRoot("").Length > 0
                    ? string.Equals(x.MinecraftRoot(""), root, StringComparison.OrdinalIgnoreCase)
                    : Path.GetFullPath(x.Directory).StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            }
            seq = InstanceCatalog.Filter(seq, query);
            items = InstanceCatalog.Sorted(seq).ToArray();
        }
        finally { _lock.Release(); }

        var settings = await _globalSettings.GetAsync(ct).ConfigureAwait(false);
        if (settings.Network.AddRandomDelay)
            await Task.Delay(Random.Shared.Next(200, 3001), ct).ConfigureAwait(false);
        var sharedCounts = new ConcurrentDictionary<string, Lazy<(int Mods, int Saves)>>(StringComparer.OrdinalIgnoreCase);
        await Parallel.ForEachAsync(Enumerable.Range(0, items.Length),
            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 },
            async (index, token) => items[index] = await HydrateAsync(items[index], settings, token, sharedCounts: sharedCounts).ConfigureAwait(false)).ConfigureAwait(false);
        if (settings.Network.EnableDebugLogging)
            _diag.Record("DEBUG", "Instance", $"版本扫描完成，{items.Length} 个版本，耗时 {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms。");
        return ImmutableArray.CreateRange(items);
    }

    public Task<GameInstance?> GetAsync(Guid id, CancellationToken ct = default) => GetInstanceAsync(id, true, ct);

    public Task<GameInstance?> GetForContentAsync(Guid id, CancellationToken ct = default) => GetInstanceAsync(id, false, ct);

    private async Task<GameInstance?> GetInstanceAsync(Guid id, bool countFiles, CancellationToken ct)
    {
        GameInstance? item;
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try { item = await GetStoredInstanceUnlockedAsync(id, ct).ConfigureAwait(false); }
        finally { _lock.Release(); }
        if (item is null) return null;
        var settings = await _globalSettings.GetAsync(ct).ConfigureAwait(false);
        return countFiles
            ? await Task.Run(() => HydrateAsync(item, settings, ct), ct).ConfigureAwait(false)
            : await HydrateAsync(item, settings, ct, countFiles: false).ConfigureAwait(false);
    }

    private async Task<GameInstance?> GetStoredInstanceUnlockedAsync(Guid id, CancellationToken ct)
    {
        await EnsureLoadedUnlockedAsync(ct).ConfigureAwait(false);
        var item = _instances!.FirstOrDefault(x => x.Id == id);
        // Shortcuts and queued downloads may target a root other than the one currently selected.
        if (item?.MinecraftRoot("") is { Length: > 0 } directory && !_scannedRoots.Contains(directory))
        {
            await EnsureLoadedUnlockedAsync(ct, scan: true, scanDirectory: directory).ConfigureAwait(false);
            item = _instances!.FirstOrDefault(x => x.Id == id);
        }
        return item;
    }

    private async Task<GameInstance> HydrateAsync(GameInstance inst, GlobalSettings settings, CancellationToken ct,
        bool countFiles = true, ConcurrentDictionary<string, Lazy<(int Mods, int Saves)>>? sharedCounts = null)
    {
        var setup = await _setups.GetAsync(inst.Id, ct).ConfigureAwait(false);
        var shared = ResolveEffectiveIsolation(inst, setup, settings)
            ? null : inst.MinecraftRoot(settings.Download.DefaultMinecraftDirectory);
        var item = inst with { SharedDirectory = shared };
        if (!countFiles) return item;
        try
        {
            var counts = shared is not null && sharedCounts is not null
                ? sharedCounts.GetOrAdd(shared, static path => new(() => CountFiles(path))).Value
                : CountFiles(item.GameDirectory);
            // A shared root can contain different version-specific mod sets. Only share the top-level count.
            var legacy = InstanceContentService.LegacyModFolder(Path.Combine(item.GameDirectory, "mods"), inst.GameVersion);
            var extra = legacy is null ? 0 : InstanceContentService.ModArchives(legacy).Count();
            return item with { ModCount = counts.Mods + extra, SaveCount = counts.Saves };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return item; }
    }

    public async Task<GameInstance> CreateAsync(CreateInstanceRequest request, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            throw new ArgumentException("实例名称不能为空。", nameof(request));

        var settings = await _globalSettings.GetAsync(ct).ConfigureAwait(false);
        VersionProfile.RequireName(request.GameVersion.Trim());
        var mcRoot = settings.Download.DefaultMinecraftDirectory;
        var baseDir = string.IsNullOrWhiteSpace(request.Directory)
            ? Path.Combine(mcRoot, "versions", VersionProfile.RequireName(SanitizeFolderName(request.Name)))
            : request.Directory;
        baseDir = Path.GetFullPath(baseDir);
        LaunchCompatibility.ValidatePath(baseDir);

        var loaders = request.Loaders.IsDefaultOrEmpty
            ? ImmutableArray.Create(new LoaderInfo(LoaderType.Vanilla, request.GameVersion))
            : request.Loaders;

        var inst = new GameInstance(
            Guid.NewGuid(),
            request.Name.Trim(),
            request.GameVersion.Trim(),
            baseDir,
            "常用实例",
            false,
            null,
            TimeSpan.Zero,
            loaders,
            0,
            0,
            "版本独立隔离已启用");

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedUnlockedAsync(ct).ConfigureAwait(false);
            var existingIndex = _instances!.FindIndex(existing =>
                string.Equals(Path.GetFullPath(existing.Directory), baseDir, StringComparison.OrdinalIgnoreCase));
            if (existingIndex >= 0)
            {
                return await HydrateAsync(_instances[existingIndex], settings, ct).ConfigureAwait(false);
            }
            NexoPaths.EnsureMinecraftStructure(inst.MinecraftRoot(mcRoot), baseDir);
            _instances!.Add(inst);
            await SaveUnlockedAsync(ct).ConfigureAwait(false);
        }
        finally { _lock.Release(); }

        progress?.Report(new("创建完成", 1, 1, $"实例 {inst.Name} 已就绪"));
        _diag.Record("INFO", "Instance", $"Created instance '{inst.Name}' ({inst.GameVersion}) at {inst.Directory}");
        return await HydrateAsync(inst, settings, ct).ConfigureAwait(false);
    }

    public async Task<GameInstance> CommitInstallationAsync(GameInstance staged, string targetDirectory,
        bool forceIsolation, CancellationToken ct = default, VersionSetup? initialSetup = null)
    {
        var final = staged with { Directory = Path.GetFullPath(targetDirectory), SharedDirectory = null, Discovered = false,
            HasVersionFile = File.Exists(Path.Combine(staged.Directory, Path.GetFileName(targetDirectory) + ".json")) };
        var settings = await _globalSettings.GetAsync(ct).ConfigureAwait(false);
        var root = final.MinecraftRoot(settings.Download.DefaultMinecraftDirectory);
        if (!string.Equals(Path.GetDirectoryName(final.Directory), Path.Combine(root, "versions"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("安装目标必须是游戏版本目录。");
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedUnlockedAsync(ct).ConfigureAwait(false);
            if (_instances!.Any(i => string.Equals(Path.GetFullPath(i.Directory), final.Directory, StringComparison.OrdinalIgnoreCase))
                || Directory.Exists(final.Directory)) throw new IOException($"版本「{final.Name}」已存在。");
            ct.ThrowIfCancellationRequested();
            Directory.Move(staged.Directory, final.Directory);
            _instances!.Add(final);
            try
            {
                if (forceIsolation || initialSetup is not null)
                {
                    var setup = initialSetup ?? new VersionSetup();
                    if (forceIsolation) setup = setup with { Isolation = IsolationMode.Enabled };
                    await _setups.SaveAsync(final.Id, setup, CancellationToken.None).ConfigureAwait(false);
                }
                await SaveUnlockedAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                _instances.Remove(final);
                Directory.Move(final.Directory, staged.Directory);
                if (forceIsolation || initialSetup is not null) await _setups.ResetAsync(final.Id, CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally { _lock.Release(); }
        return await HydrateAsync(final, settings, CancellationToken.None).ConfigureAwait(false);
    }

    public Task SetCategoryAsync(Guid id, InstanceCategory category, CancellationToken ct = default) =>
        category is >= InstanceCategory.Automatic and <= InstanceCategory.AprilFools ? MutateAsync(id, x => x with { Category = category }, ct)
            : throw new ArgumentOutOfRangeException(nameof(category));

    public Task SetDisplayAsync(Guid id, InstanceCategory category, string? icon, CancellationToken ct = default)
    {
        if (category is < InstanceCategory.Automatic or > InstanceCategory.AprilFools) throw new ArgumentOutOfRangeException(nameof(category));
        return MutateAsync(id, x => x with
        {
            Category = category,
            Icon = string.IsNullOrWhiteSpace(icon) ? null : VersionProfile.RequireName(icon)
        }, ct);
    }

    public Task SetGroupAsync(Guid id, string? group, CancellationToken ct = default) =>
        MutateAsync(id, x => x with { Group = string.IsNullOrWhiteSpace(group) ? null : group.Trim() }, ct);

    public Task SetFavoriteAsync(Guid id, bool favorite, CancellationToken ct = default) =>
        MutateAsync(id, x => x with { IsFavorite = favorite }, ct);

    public Task SetSummaryNoteAsync(Guid id, string? note, CancellationToken ct = default) =>
        MutateAsync(id, x => x with { SummaryNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim() }, ct);

    public Task UpdateLoadersAsync(Guid id, ImmutableArray<LoaderInfo> loaders, CancellationToken ct = default) =>
        MutateAsync(id, x => x with
        {
            Loaders = loaders,
            Discovered = false,
            SummaryNote = x.SummaryNote == DiscoveryNote ? null : x.SummaryNote
        }, ct);

    public async Task<GameInstance> DuplicateAsync(Guid id, string? newName = null, CancellationToken ct = default)
    {
        using var lease = OpenInstance(id);
        var src = await GetAsync(id, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("未找到指定的游戏实例。");
        var cloneName = string.IsNullOrWhiteSpace(newName) ? $"{src.Name} - 副本" : newName.Trim();
        var settings = await _globalSettings.GetAsync(ct).ConfigureAwait(false);
        var root = src.MinecraftRoot(settings.Download.DefaultMinecraftDirectory);
        using var workspace = GameInstallWorkspace.Create(root, cloneName, src.GameVersion, src.Loaders,
            autoRename: string.IsNullOrWhiteSpace(newName));
        var target = workspace.Instance with { ModpackVersion = src.ModpackVersion, Modpack = src.Modpack };
        var srcSetup = await _setups.GetAsync(src.Id, ct).ConfigureAwait(false);
        await Task.Run(() =>
        {
            foreach (var sub in new[] { "mods", "config", "resourcepacks", "shaderpacks" })
            {
                var from = Path.Combine(src.Directory, sub);
                if (Directory.Exists(from)) CopyDirectoryRecursive(from, Path.Combine(target.Directory, sub), ct);
            }
            foreach (var file in new[] { "options.txt", "optionsof.txt", "optionsshaders.txt", "servers.dat" })
            {
                var from = Path.Combine(src.Directory, file);
                if (File.Exists(from)) File.Copy(from, Path.Combine(target.Directory, file));
            }
        }, ct).ConfigureAwait(false);

        var sourceId = Path.GetFileName(Path.TrimEndingDirectorySeparator(src.Directory));
        var source = Path.Combine(src.Directory, sourceId);
        var output = Path.Combine(target.Directory, workspace.VersionName);
        if (File.Exists(source + ".json"))
        {
            var json = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(source + ".json", ct).ConfigureAwait(false))
                ?.AsObject() ?? throw new InvalidDataException("原版本清单无效。");
            json["id"] = workspace.VersionName;
            json["clientVersion"] = src.GameVersion;
            await File.WriteAllTextAsync(output + ".json", json.ToJsonString(), ct).ConfigureAwait(false);
            if (File.Exists(source + ".jar"))
            {
                await using var input = File.OpenRead(source + ".jar");
                await using var dest = File.Create(output + ".jar");
                await input.CopyToAsync(dest, ct).ConfigureAwait(false);
            }
        }
        await _setups.SaveAsync(target.Id, srcSetup, ct).ConfigureAwait(false);
        try { return await CommitInstallationAsync(target, workspace.TargetDirectory, false, ct).ConfigureAwait(false); }
        catch
        {
            await _setups.ResetAsync(target.Id, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task RepairAsync(Guid id, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        using var lease = OpenInstance(id);
        var inst = await ReadLaunchInstanceAsync(id, ct).ConfigureAwait(false);
        using var repairLease = GameInstallWorkspace.ReservePath(inst.Directory);
        EnsureInstallationAvailable(inst);
        progress?.Report(new("校验依赖", 10, 100, $"正在检查 {inst.GameVersion} 核心与资产..."));
        var settings = await _globalSettings.GetAsync(ct).ConfigureAwait(false);
        var root = inst.MinecraftRoot(settings.Download.DefaultMinecraftDirectory);
        var path = new MinecraftPath(root);
        using var configuredLauncher = _launcherFactory.Create(path, settings, ct,
            onBytesReceived: progress is ITransferProgress transfer ? transfer.Received : null);
        var launcher = configuredLauncher.Launcher;
        var launchVersionId = ResolveLaunchVersionId(root, inst);
        await GameCoreInstallService.VerifyFilesAsync(launcher, launchVersionId, progress, 10, 98, ct).ConfigureAwait(false);
        progress?.Report(new("校验完成", 100, 100, "核心与资源文件已完整补全"));
    }

    public async Task<string> ExportLaunchScriptAsync(Guid instanceId, Guid accountId, string outputPath, CancellationToken ct = default)
    {
        using var lease = OpenInstance(instanceId);
        var inst = await ReadLaunchInstanceAsync(instanceId, ct).ConfigureAwait(false);
        var accounts = await _accounts.GetAccountsAsync(ct).ConfigureAwait(false);
        var account = accounts.FirstOrDefault(x => x.Id == accountId)
            ?? throw new InvalidOperationException(MicrosoftAccountRequired);
        ValidateLoaderAccount(inst, account);
        EnsureInstallationAvailable(inst);
        // Resolve and validate the session inside Nexo on every invocation. No token or Java arguments in the script.
        return await WriteLauncherScriptAsync(inst.Id, account.Id, outputPath, ct).ConfigureAwait(false);
    }

    private static Task<string> WriteLauncherScriptAsync(Guid instanceId, Guid accountId, string path, CancellationToken ct)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("无法定位启动器文件。");
        return WriteScriptAsync(path, new LaunchTarget(instanceId, accountId).BuildScript(executable), ct);
    }

    private static async Task<string> WriteScriptAsync(string path, string text, CancellationToken ct)
    {
        var output = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var temporary = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, text, new UTF8Encoding(false), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, output, true);
            return output;
        }
        finally { try { File.Delete(temporary); } catch (IOException) { } }
    }

    public Task OpenDirectoryAsync(Guid id, CancellationToken ct = default)
    {
        return Task.Run(async () =>
        {
            var inst = await GetAsync(id, ct).ConfigureAwait(false);
            if (inst is null) return;
            Directory.CreateDirectory(inst.Directory);
            Process.Start(new ProcessStartInfo { FileName = inst.Directory, UseShellExecute = true });
        }, ct);
    }

    private async Task<JavaRuntimeInfo> ResolveJavaForLaunchAsync(GameInstance instance, VersionSetup setup,
        string root, string launchId, bool useAutomaticOnce, CancellationToken ct)
    {
        var requirements = await JavaLaunchRequirements.ReadAsync(root, launchId, instance.GameVersion, instance.Loaders, ct)
            .ConfigureAwait(false);
        return await requirements.SelectAsync(_java, instance, setup, useAutomaticOnce, ct).ConfigureAwait(false);
    }

    internal const string MicrosoftAccountRequired = "请先登录 Microsoft 游戏账户。";

    internal static async Task<(GameAccount Account, MSession Session)> ResolveLaunchSessionAsync(
        IGameAuthenticationService accounts, GameAccount requested, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!requested.IsMicrosoftProfile) throw new InvalidOperationException(MicrosoftAccountRequired);
        var accessToken = await accounts.ResolveLaunchTokenAsync(requested.Id, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(accessToken)) throw new InvalidOperationException("游戏登录已失效，请重新登录。");
        // Renewal may also update the player name. Use the refreshed profile for the game and launch commands.
        var current = (await accounts.GetAccountsAsync(ct).ConfigureAwait(false)).FirstOrDefault(a => a.Id == requested.Id);
        if (current is not { IsMicrosoftProfile: true } ||
            !Guid.TryParse(current.Uuid, out var uuid) || uuid == Guid.Empty ||
            !Guid.TryParse(requested.Uuid, out var originalId) || originalId != uuid)
            throw new InvalidOperationException("账户信息已更改，请重新选择游戏账户。");
        var session = new MSession(current.Username, accessToken, uuid.ToString("N"))
        {
            UserType = "msa"
        };
        return (current, session);
    }

    internal static async Task<(T Profile, GameAccount Account, MSession Session)> PrepareLaunchAsync<T>(
        IGameAuthenticationService accounts, GameAccount account, Func<CancellationToken, Task<T>> checkFiles,
        CancellationTokenSource preparation)
    {
        var ct = preparation.Token;
        ct.ThrowIfCancellationRequested();
        // Start verification before disk work. If either branch fails, stop and drain the
        // other before releasing the version lease or disposing the launcher's HTTP client.
        var login = ResolveLaunchSessionAsync(accounts, account, ct);
        Task<T>? files = null;
        try
        {
            if (login.IsCompleted && !login.IsCompletedSuccessfully) await login.ConfigureAwait(false);
            files = checkFiles(ct);
            var first = await Task.WhenAny(login, files).ConfigureAwait(false);
            await first.ConfigureAwait(false);
            var (verified, session) = await login.ConfigureAwait(false);
            var profile = await files.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (verified.TokenExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(1))
                (verified, session) = await ResolveLaunchSessionAsync(accounts, verified, ct).ConfigureAwait(false);
            await RequireCurrentAccountAsync(accounts, verified, ct).ConfigureAwait(false);
            return (profile, verified, session);
        }
        catch
        {
            await preparation.CancelAsync().ConfigureAwait(false);
            await ((Task)login).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (files is not null) await ((Task)files).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }
    }

    private static async Task RequireCurrentAccountAsync(IGameAuthenticationService accounts, GameAccount verified,
        CancellationToken ct)
    {
        var current = (await accounts.GetAccountsAsync(ct).ConfigureAwait(false)).FirstOrDefault(a => a.Id == verified.Id);
        if (current is not { IsMicrosoftProfile: true } || verified.TokenExpiresAt is null ||
            verified.TokenExpiresAt <= DateTimeOffset.UtcNow || current.TokenExpiresAt != verified.TokenExpiresAt ||
            current.Username != verified.Username || current.Uuid != verified.Uuid)
            throw new InvalidOperationException("游戏账户已更新或登录已过期，请重新启动游戏。");
    }

    internal static void EnsureInstallationAvailable(GameInstance instance)
    {
        if (File.Exists(Path.Combine(instance.Directory, ".pclignore")))
            throw new IOException("该版本正在安装或维护中，请等待安装完成后再试。");
    }

    internal static void ValidateLoaderAccount(GameInstance inst, GameAccount account)
    {
        if (account.IsMicrosoftProfile) return;
        throw new InvalidOperationException(!inst.Loaders.IsDefaultOrEmpty && inst.Loaders.Any(l => l.Type == LoaderType.LabyMod)
            ? "启动 LabyMod 需要登录 Microsoft 游戏账户。" : MicrosoftAccountRequired);
    }

    internal sealed record LaunchSample(DateTime At, bool Success, Dictionary<string, long> Stages)
    {
        public long Total => Stages.Values.Sum();
    }

    private static string HistoryKey(Guid id) => Path.Combine(NexoPaths.DataRoot, "launch-history", id.ToString("N"));
    private static LaunchSample[] ReadHistory(string? data) => data == null ? [] : JsonSerializer.Deserialize<LaunchSample[]>(data) ?? [];
    internal static LaunchSample[] LaunchHistory(Guid id) => ReadHistory(LauncherStore.Read(HistoryKey(id)));

    private sealed class LaunchTimer(Guid id) : IDisposable
    {
        private readonly Dictionary<string, long> _times = [];
        private long _start = Stopwatch.GetTimestamp();
        private string _stage = "读取设置与账户";
        internal bool Success { get; set; }

        internal void Next(string stage)
        {
            var now = Stopwatch.GetTimestamp();
            _times[_stage] = (long)Stopwatch.GetElapsedTime(_start, now).TotalMilliseconds;
            _stage = stage;
            _start = now;
        }

        public void Dispose()
        {
            Next("");
            var sample = new LaunchSample(DateTime.Now, Success, _times);
            try
            {
                var key = HistoryKey(id);
                LauncherStore.Transaction(docs =>
                {
                    var history = ReadHistory(docs.Read(key));
                    docs.Write(key, JsonSerializer.Serialize(history.Prepend(sample).Take(20)));
                    return true;
                });
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                Debug.WriteLine(ex.Message);
            }
        }
    }

    public async Task<GameProcessInfo> LaunchAsync(LaunchRequest request, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        using var lease = OpenInstance(request.InstanceId);
        var inst = await ReadLaunchInstanceAsync(request.InstanceId, ct).ConfigureAwait(false);
        using var timing = new LaunchTimer(inst.Id);
        var launchStarted = Stopwatch.GetTimestamp();
        using var launchLease = GameInstallWorkspace.ReservePath(inst.Directory);
        using var sharedContent = inst.SharedDirectory == null ? null :
            GameInstallWorkspace.ReservePath(GamePathGuard.SharedContentPath(inst.GameDirectory));
        EnsureInstallationAvailable(inst);
        var setup = await _setups.GetAsync(inst.Id, ct).ConfigureAwait(false);
        var global = await _globalSettings.GetAsync(ct).ConfigureAwait(false);
        var accounts = await _accounts.GetAccountsAsync(ct).ConfigureAwait(false);
        var account = accounts.FirstOrDefault(x => x.Id == request.AccountId)
            ?? (request.AccountId == Guid.Empty ? accounts.FirstOrDefault(x => x.IsSelected) : null)
            ?? throw new InvalidOperationException(MicrosoftAccountRequired);
        ValidateLoaderAccount(inst, account);

        var sessionId = Guid.NewGuid();
        var startedAt = DateTimeOffset.Now;
        void Emit(GameProcessState st, int? pid = null, int? exit = null, string? msg = null)
        {
            var info = new GameProcessInfo(sessionId, inst.Id, pid, st, startedAt, exit, msg);
            _processEvents.Writer.TryWrite(info);
            progress?.Report(new(st.ToString(), 0, null, msg));
        }

        if (global.Network.AddRandomDelay)
            await Task.Delay(Random.Shared.Next(100, 2001), ct).ConfigureAwait(false);
        timing.Next("Java 与内存");
        progress?.Report(new("Preparing", 0, null, "正在解析 Java 与启动参数…"));
        var mcRoot = inst.MinecraftRoot(global.Download.DefaultMinecraftDirectory);
        var launchVersionId = ResolveLaunchVersionId(mcRoot, inst);
        var javaRuntime = await ResolveJavaForLaunchAsync(inst, setup, mcRoot, launchVersionId, request.UseAutomaticJavaOnce, ct)
            .ConfigureAwait(false);
        Emit(GameProcessState.Preparing, msg: $"已选择 Java {javaRuntime.Version}");

        Directory.CreateDirectory(mcRoot);
        var isolated = ResolveEffectiveIsolation(inst, setup, global);
        var activeGameDir = isolated ? inst.Directory : mcRoot;
        var (maxMemMb, minMemMb) = await ResolveMemoryAllocationAsync(inst, setup, global, javaRuntime, activeGameDir, ct).ConfigureAwait(false);

        if (isolated) Directory.CreateDirectory(inst.Directory);
        var mcPath = CreateLaunchPath(mcRoot, inst, isolated);
        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var configuredLauncher = _launcherFactory.Create(mcPath, global, preparation.Token,
            onBytesReceived: progress is ITransferProgress transfer ? transfer.Received : null);
        var launcher = configuredLauncher.Launcher;
        timing.Next("账户验证与文件校验");
        Emit(GameProcessState.Preparing, msg: $"正在验证游戏账户 {account.Username}…");
        if (!setup.DisableFileVerification)
            Emit(GameProcessState.CheckingFiles, msg: $"正在校验 {launchVersionId} 文件完整性...");
        var (profile, authenticated, session) = await PrepareLaunchAsync(_accounts, account, token => setup.DisableFileVerification
            ? GameVersionCatalog.ResolveAsync(launcher, launchVersionId, token)
            : GameCoreInstallService.VerifyFilesAsync(launcher, launchVersionId, progress, 30, 75, token), preparation).ConfigureAwait(false);
        account = authenticated;

        if (global.Network.EnableDebugLogging)
            _diag.Record("DEBUG", "Launch", $"启动准备完成，隔离={isolated}，校验={!setup.DisableFileVerification}，" +
                $"内存={minMemMb}–{maxMemMb} MB，运行库={profile.Libraries?.Count ?? 0}，耗时 {Stopwatch.GetElapsedTime(launchStarted).TotalMilliseconds:0} ms。");

        timing.Next("游戏配置与启动前命令");
        try { LauncherProfiles.UpdatePlayer(mcRoot, account); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException)
        {
            _diag.Record("WARN", "Launch", $"无法更新本地启动档案，保留原文件（{ex.GetType().Name}）");
        }
        var extraJvmList = new List<MArgument>();

        var effectiveWindowMode = ResolveEffectiveWindowMode(setup, global);

        var release = LaunchCompatibility.ResolveGameRelease(profile);
        if (!SupportsQuickPlay(inst.GameVersion, release))
        {
            if (!string.IsNullOrWhiteSpace(request.WorldName))
                Emit(GameProcessState.Preparing, msg: "此游戏版本不支持快速进入存档，将以普通方式启动。");
            else if ((!string.IsNullOrWhiteSpace(request.ServerAddress) || !string.IsNullOrWhiteSpace(setup.AutoJoinServer))
                && !inst.Loaders.IsDefaultOrEmpty && inst.Loaders.Any(l => l.Type == LoaderType.OptiFine))
                Emit(GameProcessState.Preparing, msg: "此版本的 OptiFine 可能会导致自动进入服务器失败。");
        }
        SyncPreLaunchOptionsTxt(activeGameDir, inst.GameVersion, effectiveWindowMode, global.Download.AutoChangeLanguage,
            global.Language, release);
        var renderer = ResolveRenderer(setup, global.Launch);
        if (renderer is "zink" or "llvmpipe" or "d3d12")
        {
            Emit(GameProcessState.Downloading, msg: "正在准备图形渲染器…");
            var jar = await EnsureMesaLoaderAsync(javaRuntime.Architecture, global, ct).ConfigureAwait(false);
            extraJvmList.Add(new MArgument(FormatJavaAgentArg(jar, renderer)));
        }
        var requestedTitle = ResolveWindowTitle(setup, global.Launch);
        var launcherId = await ResolveLauncherIdAsync(requestedTitle, setup, global.Launch, ct).ConfigureAwait(false);
        var titleTemplate = ExpandLaunchText(requestedTitle, inst, account, javaRuntime.ExecutablePath, mcRoot,
            activeGameDir, includeTime: false, launcherId: launcherId);
        await RunPreLaunchCommandsAsync(inst, account, javaRuntime.ExecutablePath, mcRoot, activeGameDir, setup,
            global.Launch, msg => Emit(GameProcessState.Preparing, msg: msg), ct, launcherId).ConfigureAwait(false);

        Emit(GameProcessState.Starting, msg: $"正在使用 {javaRuntime.Vendor} {javaRuntime.Version} 启动 {launchVersionId}...");
        timing.Next("构建并启动进程");
        var process = await BuildLaunchProcessAsync(launcher, profile, inst, setup, global, javaRuntime, session,
            maxMemMb, minMemMb, extraJvmList, request, ct).ConfigureAwait(false);
        process.StartInfo.UseShellExecute = false;
        process.StartInfo.RedirectStandardOutput = true;
        process.StartInfo.RedirectStandardError = true;
        process.StartInfo.WorkingDirectory = activeGameDir;
        process.StartInfo.Environment["appdata"] = mcRoot;
        process.StartInfo.CreateNoWindow = true;
        if (Path.GetDirectoryName(process.StartInfo.FileName) is { Length: > 0 } javaFolder)
        {
            var path = process.StartInfo.Environment["PATH"] ?? "";
            if (!path.Split(Path.PathSeparator).Contains(javaFolder, StringComparer.OrdinalIgnoreCase))
                process.StartInfo.Environment["PATH"] = path + Path.PathSeparator + javaFolder;
        }
        ApplyRendererEnvironment(process.StartInfo, renderer);
        try
        {
            // A renderer download, native extraction or user command may have taken minutes.
            await RequireCurrentAccountAsync(_accounts, account, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            ApplyGpuPreference(process.StartInfo.FileName, global.Launch.SetGpuPreference);
            if (!process.Start()) throw new InvalidOperationException("游戏进程无法启动。");
            timing.Next("等待游戏就绪");
            startedAt = DateTimeOffset.Now;
        }
        catch { process.Dispose(); throw; }
        try
        {
            var requestedPriority = GameProcessPriorityPolicy.Resolve(global.Launch.ProcessPriority);
            if (requestedPriority != ProcessPriorityClass.Normal)
                process.PriorityClass = requestedPriority;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
                                   or NotSupportedException or UnauthorizedAccessException)
        {
            _diag.Record("WARN", "Launch", $"Could not apply {global.Launch.ProcessPriority} process priority: {ex.Message}");
        }

        var runningInfo = new GameProcessInfo(sessionId, inst.Id, process.Id, GameProcessState.Running, startedAt, null, "游戏进程运行中");
        var game = new RunningGame(process, runningInfo, inst.Name, activeGameDir, progress);
        _running[sessionId] = game;
        _gameLogs.Writer.TryWrite(new(game.Session, $"[Nexo] 启动实例 {inst.Name} ({launchVersionId}) PID={runningInfo.ProcessId} RAM={maxMemMb}MB"));
        _diag.Record("INFO", "Launch", $"Started {inst.Name} (PID={runningInfo.ProcessId}, RAM={maxMemMb}MB, Java={javaRuntime.Version})");
        var activeLease = launchLease.Transfer();
        var sharedLease = sharedContent?.Transfer();
        _ = Task.Run(async () =>
        {
            using (sharedLease) await WatchGameAsync(game, activeLease).ConfigureAwait(false);
        });
        try
        {
            if (OperatingSystem.IsWindows())
                _ = WatchGameWindowAsync(game, titleTemplate, effectiveWindowMode == WindowResolutionMode.Maximized);
            var started = await game.Startup.Task.WaitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (started.State == GameProcessState.Running)
            {
                try
                {
                    GameInstance? updated = null;
                    await MutateAsync(inst.Id, x => updated = RecordLaunch(x, startedAt), CancellationToken.None).ConfigureAwait(false);
                    started = started with { LaunchCount = updated?.LaunchCount };
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _diag.Record("WARN", "Launch", $"无法记录启动次数：{ex.Message}");
                }
            }
            timing.Success = started.State == GameProcessState.Running;
            return started;
        }
        catch
        {
            await StopAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    internal static GameInstance RecordLaunch(GameInstance instance, DateTimeOffset started) => instance with
    {
        LastPlayed = started,
        LaunchCount = Math.Clamp(instance.LaunchCount, 0, long.MaxValue - 1) + 1
    };


    internal static string ExpandWindowTitle(string? template, GameInstance inst, string username)
    {
        if (string.IsNullOrWhiteSpace(template)) return "";
        return ExpandWindowClock(template.Trim()
            .Replace("{vername}", inst.Name, StringComparison.OrdinalIgnoreCase)
            .Replace("{name}", inst.Name, StringComparison.OrdinalIgnoreCase)
            .Replace("{version}", inst.GameVersion, StringComparison.OrdinalIgnoreCase)
            .Replace("{username}", username, StringComparison.OrdinalIgnoreCase)
            .Replace("{user}", username, StringComparison.OrdinalIgnoreCase)
            .Replace("{launcher}", "Nexo", StringComparison.OrdinalIgnoreCase), DateTime.Now);
    }

    private async Task<(int MaxMb, int MinMb)> ResolveMemoryAllocationAsync(
        GameInstance inst, VersionSetup setup, GlobalSettings global, JavaRuntimeInfo javaRuntime, string activeGameDir, CancellationToken ct)
    {
        var mode = setup.MemoryMode == MemoryAllocationMode.FollowGlobal ? global.Launch.DefaultMemoryMode : setup.MemoryMode;
        var is32Bit = javaRuntime.Architecture.Equals("x86", StringComparison.OrdinalIgnoreCase);
        long available = 0;
        var count = 0;
        if (mode != MemoryAllocationMode.Custom)
        {
            var snapshot = await _setups.GetMemorySnapshotAsync(ct).ConfigureAwait(false);
            available = Math.Max(0, snapshot.TotalBytes - snapshot.SystemUsedBytes);
            count = VersionSetupService.CountMemoryMods(inst, activeGameDir);
        }
        var maxMb = VersionSetupService.MemoryLimitMb(inst, setup, global.Launch, available, count, is32Bit);
        return (maxMb, ResolveInitialMemory(setup, global.Launch, maxMb));
    }

    internal static void AppendPclJvmArguments(
        List<MArgument> target, VersionSetup setup, GlobalSettings global, JavaRuntimeInfo javaRuntime, int maxMemMb)
    {
        var jvmArgsRaw = !string.IsNullOrWhiteSpace(setup.JvmPrefixArgs) ? setup.JvmPrefixArgs : global.Launch.DefaultJvmPrefixArgs;
        var userTokens = SplitCommandLineArgs(jvmArgsRaw);

        // PCL _ApplyEncodingArguments 1:1
        if (javaRuntime.MajorVersion > 8)
        {
            if (!userTokens.Any(a => a.StartsWith("-Dstdout.encoding=", StringComparison.OrdinalIgnoreCase)))
                target.Add(new MArgument("-Dstdout.encoding=UTF-8"));
            if (!userTokens.Any(a => a.StartsWith("-Dstderr.encoding=", StringComparison.OrdinalIgnoreCase)))
                target.Add(new MArgument("-Dstderr.encoding=UTF-8"));
        }
        if (javaRuntime.MajorVersion >= 18
            && !userTokens.Any(a => a.StartsWith("-Dfile.encoding=", StringComparison.OrdinalIgnoreCase)))
        {
            target.Add(new MArgument("-Dfile.encoding=COMPAT"));
        }

        // PCL always-on Log4j2 safety flag
        if (!userTokens.Any(a => a.StartsWith("-Dlog4j2.formatMsgNoLookups=", StringComparison.OrdinalIgnoreCase)))
            target.Add(new MArgument("-Dlog4j2.formatMsgNoLookups=true"));

        if (setup.UseDebugLog4j)
        {
            if (!userTokens.Any(a => a.StartsWith("-Dforge.logging.console.level=", StringComparison.OrdinalIgnoreCase)))
                target.Add(new MArgument("-Dforge.logging.console.level=debug"));
            if (!userTokens.Any(a => a.StartsWith("-Dfabric.log.level=", StringComparison.OrdinalIgnoreCase)))
                target.Add(new MArgument("-Dfabric.log.level=debug"));
        }

        // PCL Preferred IP stack (IPv4 / JavaDefault / IPv6)
        var ipStack = (global.Launch.PreferredIpStack ?? "JavaDefault").Trim();
        var ipVersion = ipStack.ToLowerInvariant() switch { "ipv4" => "4", "ipv6" => "6", _ => null };
        if (ipVersion is not null)
        {
            foreach (var property in new[] { "Stack", "Addresses" })
            {
                var prefix = $"-Djava.net.preferIPv{ipVersion}{property}=";
                if (!userTokens.Any(a => a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                    target.Add(new MArgument(prefix + "true"));
            }
        }

        // PCL young-generation sizing (-Xmn = floor(Xmx * 0.15)) when not explicitly overridden
        if (!userTokens.Any(a => a.StartsWith("-Xmn", StringComparison.OrdinalIgnoreCase)))
        {
            var xmnMb = Math.Max(1, (int)Math.Floor(maxMemMb * 0.15));
            target.Add(new MArgument($"-Xmn{xmnMb}m"));
        }

        foreach (var tok in userTokens)
            target.Add(new MArgument(tok));
    }

    internal static bool ResolveEffectiveIsolation(GameInstance inst, VersionSetup setup, GlobalSettings global)
    {
        if (setup.Isolation == IsolationMode.Enabled) return true;
        if (setup.Isolation == IsolationMode.Disabled) return false;
        if (global.Launch.DefaultIsolation == IsolationMode.Disabled) return false;

        var policy = (global.Launch.IsolationPolicy ?? "All").Trim();
        var isModded = inst.SupportsMods;
        var isNonRelease = inst.VersionKind is "snapshot" or "old_alpha" or "old_beta"
            || InstanceCatalog.IsAprilFools(inst.GameVersion, inst.ReleasedAt, inst.VersionKind)
            || !MinecraftVersionHelper.TryParseReleaseNumbers(inst.GameVersion, out _, out _, out _)
            || inst.GameVersion.Contains('w', StringComparison.OrdinalIgnoreCase)
            || inst.GameVersion.Contains("pre", StringComparison.OrdinalIgnoreCase)
            || inst.GameVersion.Contains("rc", StringComparison.OrdinalIgnoreCase)
            || inst.GameVersion.Contains("snapshot", StringComparison.OrdinalIgnoreCase);

        return policy.ToLowerInvariant() switch
        {
            "disabled" or "none" => false,
            "moddedonly" => isModded,
            "nonrelease" => isNonRelease,
            "moddedandnonrelease" => isModded || isNonRelease,
            _ => true
        };
    }

    private static List<MArgument> BuildExtraGameArguments(VersionSetup setup, GlobalSettings global)
    {
        var raw = !string.IsNullOrWhiteSpace(setup.GameSuffixArgs) ? setup.GameSuffixArgs : global.Launch.DefaultGameSuffixArgs;
        return SplitCommandLineArgs(raw).Select(a => new MArgument(a)).ToList();
    }

    internal static bool SupportsQuickPlay(string mcVersion, DateTime release) =>
        release.Year > 2000 ? release.Date > new DateTime(2023, 4, 4)
            : MinecraftVersionHelper.IsAtLeast(mcVersion, "1.20", snapshotDefault: false);

    internal static void ApplyQuickPlayArguments(
        List<MArgument> extraGame,
        string mcVersion,
        string? serverAddress,
        string? worldName,
        out string? legacyServerIp,
        out int legacyServerPort,
        DateTime release = default)
    {
        legacyServerIp = null;
        legacyServerPort = 25565;
        var isModernQuickPlay = SupportsQuickPlay(mcVersion, release);

        if (!string.IsNullOrWhiteSpace(worldName))
        {
            if (isModernQuickPlay)
            {
                extraGame.Add(new MArgument("--quickPlaySingleplayer"));
                extraGame.Add(new MArgument(worldName.Trim()));
            }
            return;
        }

        if (string.IsNullOrWhiteSpace(serverAddress)) return;
        var parsed = MinecraftServerAddressResolver.Parse(serverAddress);
        if (isModernQuickPlay)
        {
            var hostFormatted = parsed.Host.Contains(':') && !parsed.Host.StartsWith('[')
                ? $"[{parsed.Host}]"
                : parsed.Host;
            var target = parsed.HasExplicitPort ? $"{hostFormatted}:{parsed.Port}" : hostFormatted;
            extraGame.Add(new MArgument("--quickPlayMultiplayer"));
            extraGame.Add(new MArgument(target));
        }
        else
        {
            legacyServerIp = parsed.Host;
            legacyServerPort = parsed.Port;
        }
    }

    private static WindowResolutionMode ResolveEffectiveWindowMode(VersionSetup setup, GlobalSettings global) =>
        setup.WindowMode == WindowResolutionMode.Default && global.Launch.DefaultWindowMode != WindowResolutionMode.Default
            ? global.Launch.DefaultWindowMode
            : setup.WindowMode;

    private static string ResolveVersionType(VersionSetup setup, GlobalSettings global)
    {
        if (!string.IsNullOrWhiteSpace(setup.CustomVersionInfo)) return setup.CustomVersionInfo.Trim();
        if (!string.IsNullOrWhiteSpace(global.Launch.DefaultCustomInfo)) return global.Launch.DefaultCustomInfo.Trim();
        return "";
    }

    // MArgument quotes the entire token once, including agent paths containing spaces.
    private static string FormatJavaAgentArg(string agentJar, string argument) => $"-javaagent:{agentJar}={argument}";

    internal static List<string> SplitCommandLineArgs(string? raw)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return result;
        var current = new StringBuilder();
        for (var i = 0; i < raw.Length;)
        {
            while (i < raw.Length && char.IsWhiteSpace(raw[i])) i++;
            if (i == raw.Length) break;
            current.Clear();
            var quoted = false;
            while (i < raw.Length && (quoted || !char.IsWhiteSpace(raw[i])))
            {
                var start = i;
                while (i < raw.Length && raw[i] == '\\') i++;
                var count = i - start;
                if (i < raw.Length && raw[i] == '"')
                {
                    // A pair of backslashes before a quote is one literal backslash.
                    // An unmatched one escapes the quote, including inside a quoted value.
                    current.Append('\\', count / 2);
                    i++;
                    if ((count & 1) != 0) current.Append('"');
                    else if (quoted && i < raw.Length && raw[i] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else quoted = !quoted;
                }
                else
                {
                    current.Append('\\', count);
                    if (i == raw.Length || (!quoted && char.IsWhiteSpace(raw[i]))) break;
                    current.Append(raw[i++]);
                }
            }
            result.Add(current.ToString());
        }
        return result;
    }

    private static void ApplyRendererEnvironment(ProcessStartInfo psi, string? renderer)
    {
        if (string.IsNullOrWhiteSpace(renderer)) return;
        var r = renderer.Trim().ToLowerInvariant();
        if (r.Contains("software") || r.Contains("llvmpipe"))
        {
            psi.Environment["LIBGL_ALWAYS_SOFTWARE"] = "1";
            psi.Environment["GALLIUM_DRIVER"] = "llvmpipe";
        }
        else if (r.Contains("zink") || r.Contains("vulkan"))
        {
            psi.Environment["MESA_LOADER_DRIVER_OVERRIDE"] = "zink";
        }
        else if (r.Contains("d3d12"))
        {
            psi.Environment["GALLIUM_DRIVER"] = "d3d12";
        }
        else if (r.Contains("angle"))
        {
            psi.Environment["ANGLE_DEFAULT_PLATFORM"] = "d3d11";
        }
    }

    private async Task WatchGameWindowAsync(RunningGame game, string titleTemplate, bool maximize)
    {
        try
        {
            var process = game.Process;
            var pid = (uint)process.Id;
            var template = titleTemplate.Trim();
            var hasClock = template.Contains("{time}", StringComparison.OrdinalIgnoreCase);
            var hasDate = template.Contains("{date}", StringComparison.OrdinalIgnoreCase);
            var lastDate = default(DateTime);
            var expanded = template;
            var caption = new char[Math.Max(512, template.Length + 32)];
            var maximized = false;
            long appearedAt = 0;
            nint hwnd = 0;

            // One lookup serves both startup detection and preferences. A GLFW window may be
            // replaced during initialization, so only reuse a visible handle owned by this JVM.
            while (!game.Finished.Task.IsCompleted && !process.HasExited)
            {
                if (game.Startup.Task.IsCompleted && !maximize && template.Length == 0) return;
                await Task.Delay(hwnd == 0 ? 300 : maximize && !maximized ? 250 : template.Length == 0 ? 2000 : 1000)
                    .ConfigureAwait(false);
                if (game.Finished.Task.IsCompleted || process.HasExited) return;

                if (hwnd == 0 || !IsWindowVisible(hwnd) || GetWindowThreadProcessId(hwnd, out var owner) == 0 || owner != pid)
                {
                    hwnd = FindGameWindowForProcess(pid);
                    if (hwnd == 0) continue;
                    appearedAt = Stopwatch.GetTimestamp();
                    maximized = false;
                    game.Update(this, 4);
                }

                if (template.Length > 0)
                {
                    var now = DateTime.Now;
                    if (hasClock || hasDate && now.Date != lastDate)
                    {
                        expanded = ExpandWindowClock(template, now);
                        lastDate = now.Date;
                    }
                    if (caption.Length <= expanded.Length) caption = new char[expanded.Length + 2];
                    var length = GetCaption(hwnd, caption, caption.Length);
                    if (!expanded.AsSpan().SequenceEqual(caption.AsSpan(0, length)))
                        SendMessageTimeoutW(hwnd, 0x000C /* WM_SETTEXT */, 0, expanded, 0x0002 /* SMTO_ABORTIFHUNG */, 250, out _);
                }

                if (maximize && !maximized && Stopwatch.GetElapsedTime(appearedAt).TotalSeconds >= 2)
                    maximized = ShowWindowAsync(hwnd, 3 /* SW_MAXIMIZE */);
            }
        }
        catch (InvalidOperationException) when (game.Finished.Task.IsCompleted) { }
        catch (Exception ex)
        {
            _diag.Record("WARN", "Launch", $"无法跟踪游戏窗口（{ex.GetType().Name}）");
        }
    }

    private static string ExpandWindowClock(string template, DateTime now) =>
        template.Replace("{date}", now.ToString("yyyy/MM/dd"), StringComparison.OrdinalIgnoreCase)
            .Replace("{time}", now.ToString("HH:mm:ss"), StringComparison.OrdinalIgnoreCase);

    private static IntPtr FindGameWindowForProcess(uint pid)
    {
        IntPtr found = IntPtr.Zero;
        var classBuf = new StringBuilder(128);
        var titleBuf = new StringBuilder(256);
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var wpid);
            if (wpid != pid || !IsWindowVisible(hwnd)) return true;

            classBuf.Clear();
            GetClassNameW(hwnd, classBuf, classBuf.Capacity);
            var cls = classBuf.ToString();
            if (cls is not ("GLFW30" or "LWJGL" or "SunAwtFrame"))
                return true;

            titleBuf.Clear();
            GetWindowTextW(hwnd, titleBuf, titleBuf.Capacity);
            var title = titleBuf.ToString();
            // Skip FML/Quilt splash screens and GLFW hidden/popup windows until main game window appears
            if (title.Equals("PopupMessageWindow", StringComparison.OrdinalIgnoreCase)
                || title.StartsWith("FML", StringComparison.OrdinalIgnoreCase)
                || title.StartsWith("Quilt Loader", StringComparison.OrdinalIgnoreCase)
                || title.StartsWith("GLFW", StringComparison.OrdinalIgnoreCase))
                return true;

            found = hwnd;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint SendMessageTimeoutW(nint hWnd, uint message, nuint wParam, string text, uint flags, uint timeout, out nuint result);
    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetCaption(nint hWnd, [Out] char[] text, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);


    public async IAsyncEnumerable<GameProcessInfo> WatchProcessesAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var evt in _processEvents.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            yield return evt;
    }

    public async IAsyncEnumerable<string> WatchGameLogsAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var line in WatchGameLogEntriesAsync(ct).ConfigureAwait(false))
            yield return line.Text;
    }

    public IAsyncEnumerable<GameLogEntry> WatchGameLogEntriesAsync(CancellationToken ct = default) =>
        _gameLogs.Reader.ReadAllAsync(ct);

    private async Task MutateAsync(Guid id, Func<GameInstance, GameInstance> fn, CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedUnlockedAsync(ct).ConfigureAwait(false);
            var idx = _instances!.FindIndex(x => x.Id == id);
            if (idx >= 0)
            {
                var previous = _instances[idx];
                _instances[idx] = fn(previous);
                try { await SaveUnlockedAsync(ct).ConfigureAwait(false); }
                catch { _instances[idx] = previous; throw; }
            }
        }
        finally { _lock.Release(); }
    }

    private readonly HashSet<string> _scannedRoots = new(StringComparer.OrdinalIgnoreCase);

    private async Task EnsureLoadedUnlockedAsync(CancellationToken ct, bool scan = false, string? scanDirectory = null)
    {
        var dirty = false;
        if (_instances is null)
        {
            NexoPaths.EnsureAll();
            List<GameInstance> loaded = [];
            if (LauncherStore.Exists(NexoPaths.InstancesFile))
            {
                var json = await LauncherStore.ReadAsync(NexoPaths.InstancesFile, ct).ConfigureAwait(false);
                loaded = JsonSerializer.Deserialize<List<GameInstance>>(json, JsonOptions) ?? [];
            }
            _instances = loaded.Where(x => !IsUninstalledStarterEntry(x))
                .DistinctBy(x => Path.TrimEndingDirectorySeparator(Path.GetFullPath(x.Directory)), StringComparer.OrdinalIgnoreCase).ToList();
            dirty = _instances.Count != loaded.Count;
            scan = true;
        }
        if (!scan) return;
        var mcRoot = string.IsNullOrWhiteSpace(scanDirectory)
            ? (await _globalSettings.GetAsync(ct).ConfigureAwait(false)).Download.DefaultMinecraftDirectory
            : NexoPaths.NormalizeMinecraftRoot(scanDirectory);
        var root = Path.Combine(mcRoot, "versions");
        if (Directory.Exists(root))
        {
            // Parent directory timestamps do not change when an installer completes
            // an existing folder. Inspect the individual JSON stamps on each refresh.
            dirty |= await Task.Run(() => RefreshDiscoveredVersionsUnlockedAsync(root, ct), ct).ConfigureAwait(false);
            _scannedRoots.Add(Path.TrimEndingDirectorySeparator(mcRoot));
        }
        if (dirty) await SaveUnlockedAsync(ct).ConfigureAwait(false);
    }

    private static bool IsUninstalledStarterEntry(GameInstance instance)
    {
        if (!string.Equals(instance.Name, $"Minecraft {instance.GameVersion}", StringComparison.Ordinal)
            || instance.SummaryNote?.StartsWith("默认初始实例 · 可在组件安装中添加", StringComparison.Ordinal) != true
            || instance.Loaders.Length != 1
            || instance.Loaders[0].Type != LoaderType.Vanilla
            || !string.Equals(instance.Loaders[0].Version, instance.GameVersion, StringComparison.Ordinal))
            return false;

        var directoryName = Path.GetFileName(Path.TrimEndingDirectorySeparator(instance.Directory));
        if (!string.Equals(directoryName, instance.GameVersion, StringComparison.OrdinalIgnoreCase))
            return false;

        var versionJson = Path.Combine(instance.Directory, directoryName + ".json");
        return !File.Exists(versionJson);
    }

    private static (int Mods, int Saves) CountFiles(string directory)
    {
        var modsDir = Path.Combine(directory, "mods");
        var savesDir = Path.Combine(directory, "saves");
        var modCount = InstanceContentService.ModArchives(modsDir).Count();
        var saveCount = Directory.Exists(savesDir) ? Directory.EnumerateDirectories(savesDir).Count() : 0;
        return (modCount, saveCount);
    }

    private async Task SaveUnlockedAsync(CancellationToken ct)
    {
        NexoPaths.EnsureAll();
        await LauncherStore.WriteAsync(NexoPaths.InstancesFile, JsonSerializer.Serialize(_instances, JsonOptions), ct).ConfigureAwait(false);
    }

    internal static string ResolveLaunchVersionId(string mcRoot, GameInstance inst)
    {
        if (inst.ProfileError is { Length: > 0 } issue)
            throw new InvalidDataException($"版本「{inst.Name}」无法启动，{issue} 请检查版本文件后刷新。");
        LaunchCompatibility.ValidatePath(inst.Directory);
        LaunchCompatibility.ValidatePath(mcRoot);
        var versionsDir = Path.Combine(mcRoot, "versions");

        // 1. PCLCE 1:1: Prefer instance-owned versions/<InstanceFolder>/<InstanceFolder>.json first
        // so multiple instances on the same MC version NEVER collide!
        if (!string.IsNullOrWhiteSpace(inst.Directory))
        {
            var instDirFull = Path.GetFullPath(inst.Directory);
            var versionsDirFull = Path.GetFullPath(versionsDir);
            if (instDirFull.StartsWith(versionsDirFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                var folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(instDirFull));
                if (!string.IsNullOrWhiteSpace(folderName)
                    && File.Exists(Path.Combine(instDirFull, folderName + ".json")))
                    return folderName;
            }
        }

        var nonVanilla = inst.Loaders.IsDefaultOrEmpty
            ? []
            : inst.Loaders.Where(l => l.Type != LoaderType.Vanilla).ToArray();
        // Prefer primary mod loader over secondary OptiFine/LiteLoader when resolving launch profile ID
        var orderedLoaders = nonVanilla
            .OrderBy(l => l.Type is LoaderType.OptiFine or LoaderType.LiteLoader ? 1 : 0);

        var loader = orderedLoaders.FirstOrDefault();
        if (loader is null) return VersionProfile.RequireName(inst.GameVersion);
        return VersionProfile.FindLoader(versionsDir, inst.GameVersion, loader)
            ?? throw new FileNotFoundException($"未找到 {inst.GameVersion} 对应的 {loader.Type} {loader.Version}，请在组件安装中补全。");
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir, CancellationToken ct)
    {
        if ((File.GetAttributes(sourceDir) & FileAttributes.ReparsePoint) != 0) return;
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var dir in Directory.EnumerateDirectories(sourceDir))
            CopyDirectoryRecursive(dir, Path.Combine(destDir, Path.GetFileName(dir)), ct);
    }

    private static string SanitizeFolderName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrEmpty(cleaned) ? "Instance" : cleaned;
    }
}
