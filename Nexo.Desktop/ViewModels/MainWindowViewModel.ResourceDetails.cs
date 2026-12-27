using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Download;

namespace Nexo.Desktop.ViewModels;

public sealed partial record DependencyLink(ResourceDependency Dependency, ResourceSearchItem? Project)
{
    public string Title => Project?.DisplayTitle ?? Dependency.Name;
}

public sealed partial class MainWindowViewModel
{
    private sealed record FileCatalogue(IReadOnlyList<ResourceFileVersion> Files, string[] Versions, string[] Loaders);
    private sealed record DetailState(ResourceSearchItem Project, FileCatalogue Catalogue,
        string Game, string Loader, string Channel, ResourceFileVersion File, Guid? Target);

    private readonly Stack<DetailState> _previousResources = new();
    private DetailState? _restoringResource;
    private FileCatalogue? _detailCatalogue;
    private string? _requestedDependencyFile;
    private CancellationTokenSource? _dependencyNames;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedResourceDependenciesLabel))]
    private IReadOnlyList<DependencyLink> _dependencyLinks = [];

    public bool ResourceNeedsGame => RequiresResourceTarget && !HasInstances;
    public bool ShowDlInstanceTarget => RequiresResourceTarget && HasInstances;
    public bool ShowDatapackTarget => IsSelectedDatapack && HasInstances;
    public string ResourceGameAction => UiText.Get(VersionSearchActive || ShowingHiddenInstances ? "重置筛选" : "下载游戏");

    private void NotifyResourceTarget()
    {
        OnPropertyChanged(nameof(ResourceNeedsGame));
        OnPropertyChanged(nameof(ShowDlInstanceTarget));
        OnPropertyChanged(nameof(ShowDatapackTarget));
        OnPropertyChanged(nameof(ResourceGameAction));
        OnPropertyChanged(nameof(SelectedFileCompatibilityNotice));
        OnPropertyChanged(nameof(HasSelectedFileCompatibilityNotice));
    }

    [RelayCommand]
    private async Task ChooseResourceGameAsync()
    {
        if (!ResourceNeedsGame) return;
        if (!VersionSearchActive && !ShowingHiddenInstances)
        {
            JumpToAutoInstallDownload();
            return;
        }
        try { await ResetInstanceFiltersAsync(); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { ShowToast(ex.Message, true); }
    }

    private void ResetDependencyLinks()
    {
        _dependencyNames?.Cancel();
        _dependencyNames = null;
        if (OpenDependencyCommand.IsRunning) OpenDependencyCommand.Cancel();
        var deps = SelectedDownloadFile?.Dependencies ?? default;
        if (deps.IsDefaultOrEmpty || SelectedResource is not { } project)
        {
            DependencyLinks = [];
            return;
        }
        var links = deps.Where(d => d.IsRequired && (ResourceProjectLink.ValidIdentifier(d.Id) ||
                d.Id.Length == 0 && d.VersionId is { Length: > 0 }))
            .Select(d => d with { Source = d.Source ?? project.Source })
            .Where(d => d.Source is "Modrinth" or "CurseForge" && (d.Source != project.Source || d.Id != project.Id))
            .DistinctBy(d => (d.Source, d.Id, d.VersionId)).Take(50).Select(d => new DependencyLink(d, null)).ToArray();
        DependencyLinks = links.Where(l => l.Dependency.Id.Length != 0).ToArray();
        if (links.Length != 0) _ = LoadDependencyTitlesAsync(links, project);
    }

    private async Task LoadDependencyTitlesAsync(DependencyLink[] links, ResourceSearchItem selected)
    {
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _dependencyNames = owner;
        var ct = owner.Token;
        try
        {
            // Moving through the file list should not fire a network request on every keystroke.
            await Task.Delay(220, ct);
            var resolved = await _downloads.ResolveDependencyIdsAsync([.. links.Select(l => l.Dependency)], ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(owner, _dependencyNames)) return;
            links = resolved.Where(d => ResourceProjectLink.ValidIdentifier(d.Id) && (d.Source != selected.Source || d.Id != selected.Id))
                .DistinctBy(d => (d.Source, d.Id, d.VersionId)).Select(d => new DependencyLink(d, null)).ToArray();
            if (links.Length == 0) return;
            if (!links.SequenceEqual(DependencyLinks)) DependencyLinks = links;
            var results = await _downloads.ResolveProjectsAsync(links.Select(l =>
                new ResourceProjectLink(l.Dependency.Source!, "mod", l.Dependency.Id)), ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(owner, _dependencyNames) || results.IsEmpty) return;
            var projects = results.ToDictionary(p => (p.Source, p.Id));
            DependencyLinks = links.Select(l => new DependencyLink(l.Dependency,
                projects.GetValueOrDefault((l.Dependency.Source!, l.Dependency.Id)))).ToArray();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { _diag.Record("WARN", "Download", $"无法获取前置名称，{ex.GetType().Name}"); }
        finally { if (ReferenceEquals(_dependencyNames, owner)) _dependencyNames = null; }
    }

    internal async Task ShowProjectGalleryAsync(System.Windows.FrameworkElement owner)
    {
        if (!IsResourceDetailSubpage || SelectedResource is not { Source: "Modrinth" or "CurseForge" } item) return;
        await new Views.ScreenshotPanel(item.DisplayTitle, _resourceHttp, async ct =>
        {
            if (!item.Gallery.IsDefault) return item.Gallery;
            var detail = await _downloads.GetProjectAsync(new(item.Source, item.Loader, item.Id), ct);
            if (detail == null || detail.Source != item.Source || detail.Id != item.Id || detail.Gallery.IsDefault) return [];
            return detail.Gallery;
        }).OpenAsync(owner);
    }

    internal async Task ShowOnlineRelationsAsync(System.Windows.FrameworkElement owner)
    {
        if (!IsResourceDetailSubpage || !IsSelectedMod || !CanSaveResourceFile ||
            SelectedResource is not { } current || SelectedDownloadFile is not { } file) return;
        var game = DetailFileMcVersionFilter != "全部版本" ? DetailFileMcVersionFilter :
            SelectedInstance is { } target && file.SupportsMinecraftVersion(target.GameVersion) ?
                target.GameVersion : file.MinecraftVersion;
        var loader = DetailFileLoaderFilter != "全部加载器" && file.SupportsLoader(DetailFileLoaderFilter)
            ? DetailFileLoaderFilter : ResolveSelectedLoader(file);
        var graph = new Views.ModGraphPanel(token => _downloads.ReadProjectRelationsAsync(current, file, game, loader, IncludeWiki, token));
        await graph.OpenAsync(owner);
        if (!ReferenceEquals(current, SelectedResource) || !ReferenceEquals(file, SelectedDownloadFile) ||
            _lifetime.IsCancellationRequested || graph.RequestedProject is not { ProjectId: { } id } mod) return;
        if (mod.ProjectSource == "MC 百科")
        {
            if (DownloadCenterService.ValidWikiUrl(mod.Homepage) is not { } url) return;
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); }
            catch (Exception ex) { ShowToast(ex.Message, true); }
        }
        else if (mod.ProjectSource is "Modrinth" or "CurseForge" && ResourceProjectLink.ValidIdentifier(id))
            await NavigateDependencyAsync(new(new(id, mod.DisplayName, mod.ProjectSource, VersionId: mod.ProjectVersion), null), _lifetime.Token);
    }

    [RelayCommand]
    private Task OpenDependencyAsync(DependencyLink? link, CancellationToken cancellationToken) =>
        link == null || !DependencyLinks.Any(x => x.Dependency == link.Dependency) ? Task.CompletedTask :
            NavigateDependencyAsync(link, cancellationToken);

    private async Task NavigateDependencyAsync(DependencyLink link, CancellationToken cancellationToken)
    {
        if (!IsResourceDetailSubpage || SelectedResource is not { } current ||
            SelectedDownloadFile is not { } file || _detailCatalogue is not { } catalogue || IsEnqueueingResource) return;
        if (_previousResources.Count >= 16) { ShowToast(UiText.Get("前置页面层级过多，请先返回。"), true); return; }
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        var ct = request.Token;
        try
        {
            var dep = link.Dependency;
            var project = link.Project ?? await _downloads.GetProjectAsync(new(dep.Source!, "mod", dep.Id), ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(current, SelectedResource) ||
                !ReferenceEquals(file, SelectedDownloadFile) || !IsResourceDetailSubpage) return;
            if (project?.Id != dep.Id || project.Source != dep.Source || project.Loader != "mod")
                throw new InvalidOperationException(UiText.Get("未找到对应的前置模组。"));
            _previousResources.Push(new(current, catalogue, DetailFileMcVersionFilter, DetailFileLoaderFilter,
                DetailFileChannelFilter, file, SelectedInstance?.Id));
            _requestedDependencyFile = dep.VersionId;
            OpenResourceDetailSubpage(project);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { ShowToast(ex.Message, true); }
    }

    private bool RestoreResourceDetail()
    {
        if (!_previousResources.TryPop(out var previous)) return false;
        _restoringResource = previous;
        try
        {
            OpenResourceDetailSubpage(previous.Project);
        }
        finally { _restoringResource = null; }
        return true;
    }

    private static FileCatalogue BuildCatalogue(ResourceSearchItem item, IReadOnlyList<ResourceFileVersion> source, bool hideQuilt)
    {
        var files = source.Where(f => ResourceDownloadPolicy.MatchesType(item.Loader, f)
            && !string.IsNullOrWhiteSpace(f.DownloadUrl)).ToArray();
        var hide = item.Loader == "mod" && hideQuilt && ResourceDownloadPolicy.HasMultipleModLoaders(files);
        var versions = files.SelectMany(f => f.SupportedMinecraftVersions.IsDefaultOrEmpty
                ? [f.MinecraftVersion] : f.SupportedMinecraftVersions.AsEnumerable())
            .Where(v => !string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.OrdinalIgnoreCase);
        var loaders = files.SelectMany(f => f.SupportedLoaders.IsDefaultOrEmpty
                ? [f.Loader] : f.SupportedLoaders.AsEnumerable())
            .Where(l => !string.IsNullOrWhiteSpace(l) && ResourceDownloadPolicy.ShowLoader(l, hide, true))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        return new(files, ["全部版本", .. versions], ["全部加载器", .. loaders]);
    }

    private void ApplyCatalogue(FileCatalogue data, DetailState? previous, string? requested)
    {
        _detailCatalogue = data;
        _allDownloadFileVersions = data.Files;
        _settingDetailFilters = true;
        try
        {
            DetailFileMcVersions = data.Versions;
            DetailFileLoaders = data.Loaders;
            if (previous is not null && previous.Target == SelectedInstance?.Id)
            {
                DetailFileMcVersionFilter = previous.Game;
                DetailFileLoaderFilter = previous.Loader;
                DetailFileChannelFilter = previous.Channel;
            }
            else
            {
                SetInstanceDetailFilters();
                DetailFileChannelFilter = "全部通道";
            }
        }
        finally { _settingDetailFilters = false; }
        OnPropertyChanged(nameof(HasAnyRawDownloadFiles));
        ApplyDetailFileFilters();
        var selection = previous?.File ?? (requested is null ? null : data.Files.FirstOrDefault(x => x.Id == requested));
        if (selection is not null && DownloadFileVersions.Contains(selection)) SelectedDownloadFile = selection;
        else if (requested is { Length: > 0 })
        {
            // A different release is not a substitute for a pinned dependency.
            SelectedDownloadFile = null;
            ShowToast(selection is null ? "指定的前置版本已不可用。" : "指定的前置版本与当前筛选条件不符。", true);
        }
    }
}
