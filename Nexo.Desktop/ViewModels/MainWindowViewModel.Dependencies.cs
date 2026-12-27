using System.Collections.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Download;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private sealed record PendingResourceInstall(ResourceSearchItem Project, GameInstance? Target, string? World,
        ImmutableArray<ResourceSearchItem> Required);
    private PendingResourceInstall? _pendingResource;
    private CancellationTokenSource? _dependencyRequest;
    [ObservableProperty] private bool _isCheckingDependencies;
    [ObservableProperty] private bool _hasInstallableDependencies;
    [ObservableProperty] private string _dependencySummary = "";

    [RelayCommand]
    private async Task InstallSelectedResourceAsync()
    {
        if (!CanInstallSelectedResource || SelectedResource is not { } project || SelectedDownloadFile is not { } file) return;
        var item = ResourceDownloadPolicy.SelectFile(project, file, ResolveSelectedLoader(file));
        var target = IsSelectedModpack ? null : SelectedInstance;
        var selection = new PendingResourceInstall(item, target,
            IsSelectedDatapack ? SelectedDatapackWorld?.DirectoryPath : null, []);
        if (!GlobalSettings.Download.AutoInstallDependencies || item.Loader != "mod" || target is null
            || !item.Dependencies.Any(x => x.IsRequired))
        {
            await QueueResourceSelectionAsync(selection);
            return;
        }

        using var owner = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _dependencyRequest = owner;
        IsCheckingDependencies = IsEnqueueingResource = true;
        try
        {
            var plan = await _downloads.ResolveDependenciesAsync(item, target, owner.Token);
            owner.Token.ThrowIfCancellationRequested();
            if (!plan.ToInstall.IsEmpty || !plan.Unresolved.IsEmpty)
            {
                var lines = new List<string>();
                if (!plan.ToInstall.IsEmpty)
                {
                    lines.Add("将同时安装：");
                    foreach (var dependency in plan.ToInstall)
                    {
                        var selected = dependency.Files.IsDefaultOrEmpty ? null : dependency.Files[0];
                        var version = string.IsNullOrWhiteSpace(selected?.VersionNumber) ? selected?.DisplayName : selected.VersionNumber;
                        lines.Add($"{dependency.DisplayTitle} {version ?? dependency.SelectedFileName}（{dependency.Source}）");
                    }
                }
                if (!plan.Installed.IsEmpty) lines.Add($"已安装 {plan.Installed.Length} 项，无需重复下载。");
                if (!plan.Unresolved.IsEmpty) lines.Add("请手动检查：" + string.Join("、", plan.Unresolved));
                DependencySummary = string.Join(Environment.NewLine, lines);
                HasInstallableDependencies = !plan.ToInstall.IsEmpty;
                _pendingResource = selection with { Required = plan.ToInstall };
                IsDependencyPromptOpen = true;
                return;
            }
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            if (owner.IsCancellationRequested) return;
            DependencySummary = $"无法检查前置：{ex.Message}";
            _pendingResource = selection;
            HasInstallableDependencies = false;
            IsDependencyPromptOpen = true;
            return;
        }
        finally
        {
            if (ReferenceEquals(owner, _dependencyRequest))
            {
                _dependencyRequest = null;
                IsCheckingDependencies = IsEnqueueingResource = false;
            }
        }
        await QueueResourceSelectionAsync(selection);
    }

    [RelayCommand]
    private void CancelDependencyCheck()
    {
        if (_dependencyRequest is { } request)
        {
            _dependencyRequest = null;
            request.Cancel();
            IsCheckingDependencies = IsEnqueueingResource = false;
        }
        _pendingResource = null;
        IsDependencyPromptOpen = HasInstallableDependencies = false;
        DependencySummary = "";
    }

    [RelayCommand]
    private Task InstallWithDependenciesAsync() => _pendingResource is { } selection && HasInstallableDependencies
        ? QueueResourceSelectionAsync(selection) : Task.CompletedTask;

    [RelayCommand]
    private Task InstallWithoutDependenciesAsync() => _pendingResource is { } selection
        ? QueueResourceSelectionAsync(selection with { Required = [] }) : Task.CompletedTask;

    private async Task QueueResourceSelectionAsync(PendingResourceInstall selection)
    {
        if (IsEnqueueingResource) return;
        CancelDependencyCheck();
        IsEnqueueingResource = true;
        try
        {
            if (selection.Target is { } target)
            {
                var entries = selection.Required.Reverse().Append(selection.Project).Select(item => (item, target)).ToImmutableArray();
                await _downloads.EnqueueResourcesAsync(entries, _lifetime.Token, selection.World);
            }
            else if (selection.Project.Loader == "modpack")
                await _downloads.EnqueueInstallAsync(selection.Project, ct: _lifetime.Token);
            else throw new InvalidOperationException("请先选择游戏版本。");
            if (SelectedResource?.Source == selection.Project.Source && SelectedResource.Id == selection.Project.Id &&
                SelectedDownloadFile?.Id == selection.Project.SelectedFileId && (selection.Target is null || SelectedInstance?.Id == selection.Target.Id))
            {
                ClearSubpages();
                DownloadCenterSection = "queue";
                NotifyPclNavigationState();
            }
            ShowToast(selection.Required.Length > 0
                ? $"已将 {selection.Required.Length + 1} 项加入下载队列"
                : $"已开始下载并安装：{selection.Project.DisplayTitle}");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { ShowToast($"无法开始安装：{ex.Message}", isError: true); }
        finally { IsEnqueueingResource = false; }
    }
}
