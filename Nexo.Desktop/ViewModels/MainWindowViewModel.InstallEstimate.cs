using System.Collections.Immutable;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Download;
using Nexo.Core.Java;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private InstallEstimate? _gameEstimate, _editEstimate;

    public string GameInstallEstimate => EstimateLabel(GameInstallTargetVersion, GameInstallLoaders, _gameEstimate);
    public string InstanceInstallEstimate => EstimateLabel(InstanceInstallGameVersion, InstanceInstallLoaders, _editEstimate);

    private string EstimateLabel(string version, IEnumerable<GameInstallLoaderSlot> choices, InstallEstimate? estimate)
    {
        if (string.IsNullOrWhiteSpace(version)) return "";
        var loaders = choices.Where(c => c.IsVisible && c.HasSelection && !c.IsCompanionMod)
            .Select(c => new LoaderInfo(c.Type, c.SelectedVersion!)).ToImmutableArray();
        var java = InstallEstimate.Java(version, loaders);
        var (min, max) = JavaManagerService.ResolveJavaVersionRange(version, loaders);
        if (JavaRuntimes.Count != 0 && !JavaRuntimes.Any(j => j.IsEnabled && j.MajorVersion >= min && (max == null || j.MajorVersion <= max)))
            java += "  " + UiText.Get("未检测到兼容的 Java");
        if (estimate == null) return java;
        return java + "\n" + UiText.Text("本体预计下载 {0}，可复用 {1}", InstallEstimate.Size(estimate.Transfer), InstallEstimate.Size(estimate.Reusable)) +
            "\n" + UiText.Text("安装 {0}，临时文件 {1}", InstallEstimate.Size(estimate.Total), InstallEstimate.Size(estimate.Temporary)) +
            (estimate.Free is { } free ? "  " + UiText.Text("可用 {0}", InstallEstimate.Size(free)) : "");
    }

    private async Task LoadInstallEstimateAsync(string version, bool editing, CancellationToken ct)
    {
        if (editing) _editEstimate = null;
        else _gameEstimate = null;
        var property = editing ? nameof(InstanceInstallEstimate) : nameof(GameInstallEstimate);
        OnPropertyChanged(property);
        if (_downloads is not DownloadCenterService center || string.IsNullOrWhiteSpace(version)) return;
        var folder = editing ? SelectedInstance?.MinecraftRoot("") : null;
        try
        {
            // Cancelled selection changes never initiate an extra profile request.
            await Task.Delay(280, ct);
            var estimate = await center.EstimateAsync(version, folder, ct);
            if (ct.IsCancellationRequested || version != (editing ? InstanceInstallGameVersion : GameInstallTargetVersion)) return;
            if (editing) _editEstimate = estimate;
            else _gameEstimate = estimate;
            OnPropertyChanged(property);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Preview is advisory. The installer verifies space using the actual resolved paths.
        }
    }
}
