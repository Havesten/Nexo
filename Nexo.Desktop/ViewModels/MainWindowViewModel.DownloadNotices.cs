using System.Collections.Immutable;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Download;
using Nexo.Core.Storage;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private sealed record VersionNoticeState(string? Release, string? Snapshot);
    private readonly SemaphoreSlim _noticeLock = new(1, 1);
    private ResourceProjectLink? _lastLink;
    private ResourceProjectLink? _pendingLink;
    private GameVersionManifestItem? _pendingGameVersion;
    private bool _alreadyNotified;
    private bool _refreshingAfterActivation;
    [ObservableProperty] private bool _showDownloadNotice;
    [ObservableProperty] private string _downloadNoticeLabel = "";
    [ObservableProperty] private string _downloadNoticeAction = "";

    internal void OnWindowReactivated()
    {
        if (_refreshingAfterActivation || _lifetime.IsCancellationRequested || IsEnqueueingResource || ShowQuickDownload) return;
        _ = RunPageTaskAsync(async () =>
        {
            _refreshingAfterActivation = true;
            try
            {
                if (_versionWatch is { Incomplete: true } offline) offline.Reconnect();
                else if (_versionWatch is { } watch && (watch.Count >= 49 || IsVersionSelectSubpage)) watch.Schedule();
                else if (IsVersionSelectSubpage && _versionWatch is null && !VersionRefreshBlocked)
                    await RescanInstancesAsync(_lifetime.Token);
                else if (IsLaunchPage && ActiveInstanceTab is "mods" or "resources" or "saves")
                {
                    if (_localWatch is { Incomplete: true } local) local.Reconnect();
                    else await LoadSelectedInstanceDetailsAsync();
                }
            }
            finally { _refreshingAfterActivation = false; }
        });
    }

    internal void OfferClipboardResource(string? text)
    {
        if (!GlobalSettings.Download.ReadClipboard || _lifetime.IsCancellationRequested) return;
        var link = ResourceProjectLink.ParseSingle(text, firstMatch: true);
        if (link == _lastLink) return;
        _lastLink = link;
        _pendingLink = link;
        UpdateDownloadNotice();
    }

    private void UpdateDownloadNotice()
    {
        if (_pendingLink is { } project)
        {
            DownloadNoticeLabel = $"剪贴板中有 {project.Source} 资源链接，是否查看「{project.IdOrSlug}」？";
            DownloadNoticeAction = "查看资源";
        }
        else if (_pendingGameVersion is { } version)
        {
            var label = version.Type == "snapshot" ? "快照版" : "正式版";
            DownloadNoticeLabel = $"Minecraft {label} {version.Id} 已发布。";
            DownloadNoticeAction = "查看版本";
        }
        else
        {
            ShowDownloadNotice = false;
            return;
        }
        ShowDownloadNotice = true;
    }

    [RelayCommand]
    private void DismissDownloadNotice()
    {
        if (_pendingLink is not null) _pendingLink = null;
        else _pendingGameVersion = null;
        UpdateDownloadNotice();
    }

    [RelayCommand]
    private async Task OpenDownloadNoticeAsync()
    {
        var link = _pendingLink;
        var version = _pendingGameVersion;
        DismissDownloadNotice();
        if (link is not null)
        {
            try
            {
                var page = ActivePage;
                var subpage = ActiveSubpage;
                var item = await _downloads.GetProjectAsync(link, _lifetime.Token);
                if (_lifetime.IsCancellationRequested || ActivePage != page || ActiveSubpage != subpage) return;
                if (item is null) { ShowToast("未找到此链接对应的资源。", true); return; }
                ClearSubpages();
                DownloadCenterSection = "resources";
                ActivePage = "download";
                OpenResourceDetailSubpage(item);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception ex) { ShowToast($"获取资源失败：{ex.Message}", true); }
        }
        else if (version is not null)
        {
            ClearSubpages();
            DownloadCategory = "GameCore";
            DownloadCenterSection = "resources";
            ActivePage = "download";
            OpenGameInstallSubpage(ToGameCoreItem(version));
        }
    }

    private async Task CheckMinecraftUpdatesAsync()
    {
        if (GlobalSettings.Download is { ReleaseNotice: false, SnapshotNotice: false }) return;
        var versions = await _downloads.RefreshGameVersionsAsync(_lifetime.Token);
        await RecordGameVersionNoticesAsync(versions);
    }

    internal async Task RecordGameVersionNoticesAsync(ImmutableArray<GameVersionManifestItem> versions)
    {
        if (versions.IsDefaultOrEmpty) return;
        var release = versions.Where(v => v.Type == "release" && v.ReleaseTime != DateTimeOffset.MinValue).MaxBy(v => v.ReleaseTime);
        var snapshot = versions.Where(v => v.IsPreview && !v.IsUnlisted && v.ReleaseTime != DateTimeOffset.MinValue).MaxBy(v => v.ReleaseTime);
        if (release is null && snapshot is null) return;
        var ct = _lifetime.Token;
        await _noticeLock.WaitAsync(ct);
        try
        {
            var path = Path.Combine(NexoPaths.DataRoot, "minecraft-notices.json");
            VersionNoticeState? previous = null;
            if (LauncherStore.Exists(path))
            {
                try { previous = JsonSerializer.Deserialize<VersionNoticeState>(await LauncherStore.ReadAsync(path, ct)); }
                catch (JsonException) { }
            }
            var next = new VersionNoticeState(release?.Id ?? previous?.Release, snapshot?.Id ?? previous?.Snapshot);
            if (previous == next) return;
            await LauncherStore.WriteAsync(path, JsonSerializer.Serialize(next), ct);
            if (_alreadyNotified || previous is null) return;
            var config = GlobalSettings.Download;
            if (config.SnapshotNotice && previous.Snapshot is { Length: > 0 } && previous.Snapshot != next.Snapshot)
                _pendingGameVersion = snapshot;
            else if (config.ReleaseNotice && previous.Release is { Length: > 0 } && previous.Release != next.Release)
                _pendingGameVersion = release;
            if (_pendingGameVersion is null) return;
            _alreadyNotified = true;
            UpdateDownloadNotice();
        }
        finally { _noticeLock.Release(); }
    }

    private void ApplyDownloadPreferences()
    {
        if (!GlobalSettings.Download.ReadClipboard) _pendingLink = _lastLink = null;
        if (_pendingGameVersion is { } version && !(version.Type == "snapshot"
                ? GlobalSettings.Download.SnapshotNotice : GlobalSettings.Download.ReleaseNotice))
            _pendingGameVersion = null;
        UpdateDownloadNotice();
        ApplyModFilter();
        if (GlobalSettings.Download is { ReleaseNotice: true } or { SnapshotNotice: true })
            _ = RunPageTaskAsync(CheckMinecraftUpdatesAsync);
    }
}
