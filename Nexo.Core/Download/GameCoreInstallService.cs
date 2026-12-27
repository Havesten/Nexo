using System.Collections.Immutable;
using System.Text.Json;
using CmlLib.Core;
using CmlLib.Core.Installers;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Download;

/// <summary>
/// Installs a vanilla game core and its optional loader before an instance is
/// registered in the launch list.
/// </summary>
public sealed class GameCoreInstallService : IGameCoreInstallService
{
    private readonly IGlobalSettingsService _settings;
    private readonly IInstanceContentService _content;
    private readonly MinecraftLauncherFactory _launcherFactory;
    private readonly GlobalBandwidthLimiter? _bandwidthLimiter;

    public GameCoreInstallService(
        IGlobalSettingsService settings,
        IInstanceContentService content,
        MinecraftLauncherFactory? launcherFactory = null,
        GlobalBandwidthLimiter? bandwidthLimiter = null)
    {
        _settings = settings;
        _content = content;
        _launcherFactory = launcherFactory ?? new MinecraftLauncherFactory();
        _bandwidthLimiter = bandwidthLimiter;
    }

    public Task<ImmutableArray<LoaderInfo>> InstallAsync(
        string gameVersion,
        LoaderType loaderType,
        Action<int, int>? fileProgress = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
        => InstallAsync(
            gameVersion,
            loaderType,
            null,
            fileProgress is null ? null : (done, total, _) => fileProgress(done, total),
            progress,
            null,
            null,
            ct);

    public Task<ImmutableArray<LoaderInfo>> InstallAsync(
        string gameVersion,
        LoaderType loaderType,
        string? loaderVersion,
        Action<int, int>? fileProgress = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
        => InstallAsync(
            gameVersion,
            loaderType,
            loaderVersion,
            fileProgress is null ? null : (done, total, _) => fileProgress(done, total),
            progress,
            null,
            null,
            ct);

    public async Task<ImmutableArray<LoaderInfo>> InstallAsync(
        string gameVersion,
        LoaderType loaderType,
        string? loaderVersion,
        Action<int, int, string?>? fileProgress = null,
        IProgress<OperationProgress>? progress = null,
        Func<CancellationToken, Task>? waitIfPaused = null,
        Action<long>? onBytesReceived = null,
        CancellationToken ct = default)
        => await InstallCoreAsync(null, gameVersion, loaderType, loaderVersion, fileProgress,
            progress, waitIfPaused, onBytesReceived, ct).ConfigureAwait(false);

    Task<ImmutableArray<LoaderInfo>> IGameCoreInstallService.InstallStagedAsync(
        GameInstallWorkspace workspace, string gameVersion, LoaderType loaderType, string? loaderVersion,
        Action<int, int, string?> fileProgress, IProgress<OperationProgress> progress,
        Func<CancellationToken, Task> waitIfPaused, Action<long> onBytesReceived, CancellationToken ct)
        => InstallCoreAsync(workspace, gameVersion, loaderType, loaderVersion, fileProgress,
            progress, waitIfPaused, onBytesReceived, ct);

    private async Task<ImmutableArray<LoaderInfo>> InstallCoreAsync(
        GameInstallWorkspace? workspace, string gameVersion, LoaderType loaderType, string? loaderVersion,
        Action<int, int, string?>? fileProgress, IProgress<OperationProgress>? progress,
        Func<CancellationToken, Task>? waitIfPaused, Action<long>? onBytesReceived, CancellationToken ct)
    {
        VersionProfile.RequireName(gameVersion);
        ct.ThrowIfCancellationRequested();
        if (waitIfPaused is not null)
            await waitIfPaused(ct).ConfigureAwait(false);

        var settings = await _settings.GetAsync(ct).ConfigureAwait(false);
        var minecraftRoot = workspace?.RuntimeDirectory ?? settings.Download.DefaultMinecraftDirectory;

        using var configuredLauncher = _launcherFactory.Create(
            workspace?.CreateGamePath() ?? new MinecraftPath(minecraftRoot), settings, ct, waitIfPaused, onBytesReceived, _bandwidthLimiter);
        var launcher = configuredLauncher.Launcher;

        progress?.Report(new OperationProgress("获取版本清单", 2, 100, $"正在获取 Minecraft {gameVersion} 版本清单…"));
        var version = await GameVersionCatalog.ResolveAsync(launcher, gameVersion, ct).ConfigureAwait(false);
        if (workspace is not null)
            version = await workspace.ApplyInstallFixesAsync(version, settings.Download.FixAuthlib, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (waitIfPaused is not null)
            await waitIfPaused(ct).ConfigureAwait(false);

        progress?.Report(new OperationProgress("校验游戏文件", 5, 100, $"正在校验 {version.Id} 核心与资源文件…"));
        if (workspace is not null && version.Client is { } client &&
            await workspace.TryReuseClientAsync(version.MainJarId, client.Size, client.GetSha1(), ct).ConfigureAwait(false))
            progress?.Report(new("复用客户端", 5, 100, $"已校验并复用 Minecraft {gameVersion} 客户端，正在检查资源文件…"));
        await InstallFilesAsync(launcher, version, fileProgress, ct).ConfigureAwait(false);
        progress?.Report(new OperationProgress("文件校验完成", 84, 100, $"Minecraft {gameVersion} 文件已就绪"));
        ct.ThrowIfCancellationRequested();
        if (waitIfPaused is not null)
            await waitIfPaused(ct).ConfigureAwait(false);

        var installedLoaders = ImmutableArray.Create(new LoaderInfo(LoaderType.Vanilla, gameVersion));
        if (loaderType == LoaderType.Vanilla)
            return installedLoaders;

        var requestedVersion = string.IsNullOrWhiteSpace(loaderVersion) ? "latest" : loaderVersion.Trim();
        var installedLoader = await _content.InstallLoaderInDirectoryAsync(
            minecraftRoot, gameVersion, loaderType, requestedVersion, progress, ct).ConfigureAwait(false);
        return installedLoaders.Add(installedLoader);
    }

    internal static async Task<CmlLib.Core.Version.IVersion> VerifyFilesAsync(MinecraftLauncher launcher, string versionId, IProgress<OperationProgress>? progress,
        int start, int end, CancellationToken ct, GameInstallWorkspace? workspace = null, bool fixAuthlib = false)
    {
        var version = await GameVersionCatalog.ResolveAsync(launcher, versionId, ct).ConfigureAwait(false);
        if (workspace is not null)
            version = await workspace.ApplyInstallFixesAsync(version, fixAuthlib, ct).ConfigureAwait(false);
        if (workspace is not null && version.Client is { } client)
            await workspace.TryReuseClientAsync(version.MainJarId, client.Size, client.GetSha1(), ct).ConfigureAwait(false);
        var last = start;
        void Report(int done, int total, string? name)
        {
            last = Math.Max(last, start + (int)((long)(end - start) * done / Math.Max(1, total)));
            progress!.Report(new("校验游戏文件", last, 100, $"正在校验游戏文件（已处理 {done} 项）" +
                (string.IsNullOrEmpty(name) ? "" : $" {name}")));
        }
        await InstallFilesAsync(launcher, version, progress is null ? null : Report, ct).ConfigureAwait(false);
        return version;
    }

    private static async Task InstallFilesAsync(MinecraftLauncher launcher, CmlLib.Core.Version.IVersion version,
        Action<int, int, string?>? report, CancellationToken ct)
    {
        // The source is lazy. Count only finished files and use the index as a lower bound while
        // new tasks are still entering the installer. Inline callbacks avoid scheduling each file on WPF.
        var index = launcher.GameInstaller is not VerifiedGameInstaller && version.AssetIndex?.Id is { Length: > 0 } id
            ? Path.Combine(launcher.MinecraftPath.Assets, "indexes", VersionProfile.RequireName(id) + ".json") : null;
        var files = new FileProgress(report, index, version.Libraries?.Count ?? 0);
        await launcher.InstallAsync(version, files, null, ct).ConfigureAwait(false);
        files.Finish();
    }

    internal sealed class FileProgress(Action<int, int, string?>? report, string? index, int libraries)
        : IProgress<InstallerProgressChangedEventArgs>
    {
        private readonly object _gate = new();
        private int _estimated, _done, _total, _lastReported;
        private long _nextReport, _nextProbe;

        public void Report(InstallerProgressChangedEventArgs args)
        {
            if (report is null || args.EventType != InstallerEventType.Done || args.ProgressedTasks <= 0) return;
            lock (_gate)
            {
                _total = Math.Max(_total, args.TotalTasks);
                if (args.ProgressedTasks <= _done) return;
                _done = args.ProgressedTasks;
                var now = Environment.TickCount64;
                if (now < _nextReport) return;
                if (index is not null && _estimated == 0 && now >= _nextProbe)
                {
                    _nextProbe = now + 250;
                    _estimated = EstimateFileCount(index, libraries);
                }
                _nextReport = now + 100;
                _lastReported = _done;
                report(_done, Math.Max(_estimated, Math.Max(_total, _done)), args.Name);
            }
        }

        public void Finish()
        {
            lock (_gate)
            {
                if (_done > 0 && (_lastReported != _done || _estimated > _done || _total > _done))
                    report?.Invoke(_done, _done, null);
            }
        }
    }

    internal static int EstimateFileCount(string index, int libraryCount)
    {
        if (!File.Exists(index)) return 0;
        try
        {
            using var stream = File.Open(index, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.TryGetProperty("objects", out var objects) && objects.ValueKind == JsonValueKind.Object)
                return objects.EnumerateObject().Count() + libraryCount + 2;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return 0;
    }
}
