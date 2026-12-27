using System.IO;
using System.Windows.Threading;
using Nexo.Core.Minecraft;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private LocalFolderWatch? _localWatch;
    private LocalFolderWatch? _versionWatch;
    private string? _versionWatchRoot;
    private bool _watchWindowVisible, _refreshingWatchedVersions;
    private int _versionWatchGeneration, _localWatchGeneration;
    private string[]? _pendingLocalPaths;
    internal int VersionWatchCount => _versionWatch?.Count ?? 0;

    internal void SetVersionListVisible(bool windowVisible)
    {
        var changed = _watchWindowVisible != windowVisible;
        _watchWindowVisible = windowVisible;
        UpdateVersionWatch(refreshOnResume: true);
        if (changed)
        {
            UpdateLocalWatch(refreshOnResume: windowVisible);
        }
    }

    private void StopVersionWatch()
    {
        ++_versionWatchGeneration;
        _versionWatchRoot = null;
        _versionWatch?.Dispose();
        _versionWatch = null;
    }

    private void UpdateVersionWatch(bool refreshOnResume = false, bool restart = false)
    {
        var root = _instanceCacheRoot;
        if (!_watchWindowVisible || _lifetime.IsCancellationRequested || !ShowLaunchMainPage ||
            !IsVersionSelectSubpage && (!ShowLaunchOverview || IsInstanceManageSubpage) ||
            string.IsNullOrEmpty(root) || !string.Equals(root, GlobalMinecraftDir, StringComparison.OrdinalIgnoreCase))
        {
            StopVersionWatch();
            return;
        }
        if (!restart && string.Equals(root, _versionWatchRoot, StringComparison.OrdinalIgnoreCase)) return;
        StopVersionWatch();
        if (System.Windows.Application.Current?.Dispatcher is not { } ui || ui.HasShutdownStarted) return;
        _versionWatchRoot = root;
        var generation = _versionWatchGeneration;
        var selected = SelectedInstance?.Directory;
        _ = RunPageTaskAsync(async () =>
        {
            // File system subscriptions, including those on network drives, must not delay page transitions.
            var watch = await Task.Run(() => LocalFolderWatch.ForVersions(root, selected, ui, OnVersionFolderChange));
            if (generation != _versionWatchGeneration || _lifetime.IsCancellationRequested)
            {
                watch.Dispose();
                return;
            }
            _versionWatch = watch;
            // The new directory's manifest may have arrived after the query, while
            // the watcher was being installed. Reconcile once with the handles open.
            if (refreshOnResume || restart) watch.Schedule();
        });
    }

    private bool VersionRefreshBlocked => IsOperationBusy || IsLaunching || IsConfirmDeleteOpen ||
        ShowGamePatchRequest || !string.IsNullOrEmpty(InstanceInstallConfirmation) ||
        ShowOperationPanel || _directoryChangeGate.CurrentCount == 0 || _activeVersionQueries > 0;

    private void OnVersionFolderChange(LocalFolderWatch sender)
    {
        if (sender != _versionWatch || _lifetime.IsCancellationRequested) return;
        if (VersionRefreshBlocked || _refreshingWatchedVersions)
        {
            sender.Schedule(1200);
            return;
        }
        _ = RunPageTaskAsync(async () =>
        {
            _refreshingWatchedVersions = true;
            try { await QueryInstancesAsync(_lifetime.Token, sender); }
            finally
            {
                _refreshingWatchedVersions = false;
                if (sender == _versionWatch && sender.NeedsReopen) UpdateVersionWatch(restart: true);
            }
        });
    }

    internal int LocalWatchCount => _localWatch?.Count ?? 0;

    private void StopLocalWatch()
    {
        ++_localWatchGeneration;
        _pendingLocalPaths = null;
        _localWatch?.Dispose();
        _localWatch = null;
    }

    private void UpdateLocalWatch(bool restart = false, bool refreshOnResume = false)
    {
        if (!_watchWindowVisible || _lifetime.IsCancellationRequested || !IsLaunchPage || SelectedInstance is not { } game ||
            ActiveInstanceTab is not ("resources" or "saves" or "mods"))
        {
            StopLocalWatch();
            return;
        }

        string[] paths = ActiveInstanceTab switch
        {
            "saves" when ActiveDatapackSave is { } world =>
                [Path.Combine(game.GameDirectory, "saves"), Path.Combine(world.DirectoryPath, "datapacks")],
            "saves" => [Path.Combine(game.GameDirectory, "saves"), Path.Combine(game.GameDirectory, "backups")],
            "mods" when !MinecraftVersionHelper.IsAtLeast(game.GameVersion, "1.13") &&
                Path.GetFileName(game.GameVersion) == game.GameVersion && game.GameVersion is not ("." or "..") =>
                [Path.Combine(game.GameDirectory, "mods"), Path.Combine(game.GameDirectory, "mods", game.GameVersion)],
            "mods" => [Path.Combine(game.GameDirectory, "mods")],
            _ => [Path.Combine(game.GameDirectory, ActiveResourceKind switch
            {
                "ResourcePack" => "resourcepacks", "ShaderPack" => "shaderpacks",
                "Schematic" => Path.Combine("schematics", SchematicFolder), _ => "screenshots"
            })]
        };
        if (!restart && (_pendingLocalPaths ?? _localWatch?.Paths) is { } current &&
            current.SequenceEqual(paths, StringComparer.OrdinalIgnoreCase)) return;
        StopLocalWatch();
        if (System.Windows.Application.Current?.Dispatcher is not { } ui || ui.HasShutdownStarted) return;
        var generation = _localWatchGeneration;
        _pendingLocalPaths = paths;
        _ = RunPageTaskAsync(async () =>
        {
            var watch = await Task.Run(() => new LocalFolderWatch(paths, ui, OnLocalFolderChange));
            if (generation != _localWatchGeneration || _lifetime.IsCancellationRequested)
            {
                watch.Dispose();
                return;
            }
            _pendingLocalPaths = null;
            _localWatch = watch;
            if (refreshOnResume || restart) watch.Schedule();
        });
    }

    private void OnLocalFolderChange(LocalFolderWatch sender)
    {
        if (sender != _localWatch || _lifetime.IsCancellationRequested) return;
        if (_changingMods || IsLoadingTabContent || IsLoadingResources || CheckingLocalFiles || IsOperationBusy)
        {
            sender.Schedule();
            return;
        }
        if (sender.NeedsReopen) UpdateLocalWatch(restart: true);
        _ = RunPageTaskAsync(async () =>
        {
            if (IsResourcesTab || IsSaveDatapacksOpen && ActiveDatapackSave is { } save && Directory.Exists(save.DirectoryPath))
                await LoadResourcesAsync();
            else await LoadSelectedInstanceDetailsAsync();
        });
    }

    internal static bool IsVersionInput(string? relative)
    {
        if (string.IsNullOrEmpty(relative) || relative.StartsWith(".nexo-", StringComparison.OrdinalIgnoreCase)) return false;
        var path = relative.AsSpan();
        var split = path.IndexOfAny('\\', '/');
        if (split <= 0) return false;
        var name = path[(split + 1)..];
        if (name.ContainsAny('\\', '/')) return false;
        if (name.Equals(".pclignore", StringComparison.OrdinalIgnoreCase) ||
            name.Equals(".nexo-dependency", StringComparison.OrdinalIgnoreCase)) return true;
        return name.StartsWith(path[..split], StringComparison.OrdinalIgnoreCase) &&
            (name[split..].Equals(".json", StringComparison.OrdinalIgnoreCase) ||
             name[split..].Equals(".jar", StringComparison.OrdinalIgnoreCase));
    }

    // Only watch the current list. Do not subscribe to region writes or recursively enumerate a running world.
    private sealed class LocalFolderWatch : IDisposable
    {
        private readonly List<FileSystemWatcher> _subscriptions = [];
        private readonly System.Threading.Timer _timer;
        private volatile bool _disposed;
        private volatile bool _reopen;
        private bool _incomplete;
        internal bool NeedsReopen => _reopen;
        internal bool Incomplete => _incomplete || Count == 0;

        internal void Reconnect()
        {
            _reopen = true;
            Schedule();
        }
        internal string[] Paths { get; }
        internal int Count => _subscriptions.Count;

        // Small installations need only direct child notifications. Use two handles
        // for large Windows collections, regardless of the total number of versions.
        internal static LocalFolderWatch ForVersions(string root, string? selected, Dispatcher ui, Action<LocalFolderWatch> refresh)
        {
            var versions = Path.Combine(root, "versions");
            var paths = new List<string> { versions };
            try
            {
                if (Directory.Exists(versions) && !File.GetAttributes(versions).HasFlag(FileAttributes.ReparsePoint))
                {
                    if (selected != null && string.Equals(Path.GetDirectoryName(selected), versions, StringComparison.OrdinalIgnoreCase))
                        paths.Add(selected);
                    var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
                    foreach (var dir in Directory.EnumerateDirectories(versions, "*", options))
                    {
                        if (paths.Count >= 49)
                        {
                            if (OperatingSystem.IsWindows()) return new([versions], ui, refresh, versions: true, allVersions: true);
                            break;
                        }
                        if (!Path.GetFileName(dir).StartsWith(".nexo-", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(dir, selected, StringComparison.OrdinalIgnoreCase)) paths.Add(dir);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return new(paths.ToArray(), ui, refresh, versions: true);
        }

        // ReadDirectoryChangesW on Windows needs just one handle for the entire tree.
        // Match only the fixed versions\<id>\<id>.* layout. A mod config, save, log or a
        // temporary installation must not trigger a catalog reload.
        private void WatchVersionFiles(string versions)
        {
            var files = new FileSystemWatcher(versions)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 32768,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite
            };
            files.Filters.Add("*.json");
            files.Filters.Add("*.jar");
            files.Filters.Add(".pclignore");
            files.Filters.Add(".nexo-dependency");
            void Changed(object sender, FileSystemEventArgs args)
            {
                if (IsVersionInput(args.Name) || args is RenamedEventArgs renamed && IsVersionInput(renamed.OldName))
                    Schedule();
            }
            files.Created += Changed;
            files.Changed += Changed;
            files.Deleted += Changed;
            files.Renamed += Changed;
            files.Error += (_, _) => Reconnect();
            Subscribe(files);
        }

        private void Subscribe(FileSystemWatcher source)
        {
            try
            {
                source.EnableRaisingEvents = true;
                _subscriptions.Add(source);
            }
            catch
            {
                source.Dispose();
                throw;
            }
        }

        internal LocalFolderWatch(string[] paths, Dispatcher ui, Action<LocalFolderWatch> refresh, bool versions = false,
            bool allVersions = false)
        {
            Paths = paths;
            _timer = new System.Threading.Timer(_ =>
            {
                if (!_disposed && !ui.HasShutdownStarted)
                    ui.BeginInvoke(DispatcherPriority.Background, () => { if (!_disposed) refresh(this); });
            });
            foreach (var path in paths)
            {
                try
                {
                    var exists = Directory.Exists(path);
                    var root = exists ? path : Path.GetDirectoryName(path);
                    if (root == null || !Directory.Exists(root) || File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)) continue;
                    var worlds = !versions && Path.GetFileName(path).Equals("saves", StringComparison.OrdinalIgnoreCase);
                    var catalog = versions && path == paths[0];
                    if (versions && !catalog && !exists) continue;
                    var source = new FileSystemWatcher(root, exists ? "*" : Path.GetFileName(path))
                    {
                        InternalBufferSize = versions ? 4096 : 8192,
                        NotifyFilter = !exists || worlds ? NotifyFilters.DirectoryName :
                            catalog ? NotifyFilters.DirectoryName :
                            NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite
                    };
                    if (versions && !catalog)
                    {
                        source.Filters.Clear();
                        source.Filters.Add(Path.GetFileName(path) + ".json");
                        source.Filters.Add(Path.GetFileName(path) + ".jar");
                        source.Filters.Add(".pclignore");
                        source.Filters.Add(".nexo-dependency");
                    }
                    void Changed(object sender, FileSystemEventArgs args)
                    {
                        if (args.Name?.StartsWith(".nexo-", StringComparison.OrdinalIgnoreCase) == true &&
                            !args.Name.Equals(".nexo-dependency", StringComparison.OrdinalIgnoreCase) && args is not RenamedEventArgs) return;
                        if (!exists || catalog && args.ChangeType != WatcherChangeTypes.Changed) _reopen = true;
                        Schedule();
                    }
                    source.Created += Changed;
                    source.Deleted += Changed;
                    source.Renamed += Changed;
                    if (exists && !worlds) source.Changed += Changed;
                    source.Error += (_, _) => Reconnect();
                    Subscribe(source);
                    if (allVersions && catalog && exists) WatchVersionFiles(root);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                    System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    // Retry unavailable directories on activation, without polling an offline drive.
                    _incomplete = true;
                }
            }
        }

        internal void Schedule(int delay = 360)
        {
            if (_disposed) return;
            try { _timer.Change(delay, Timeout.Infinite); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            _disposed = true;
            _timer.Dispose();
            foreach (var source in _subscriptions) source.Dispose();
            _subscriptions.Clear();
        }
    }
}
