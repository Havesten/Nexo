using Nexo.Core.Contracts.Instances;
using Nexo.Desktop.Views;
using Nexo.Core.Minecraft;
using System.Windows;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    internal async Task OpenGlobalFixesAsync(FrameworkElement owner)
    {
        if (_lifetime.IsCancellationRequested) return;
        var editor = new GameFixPanel(GlobalSettings.Launch.GameFixes, _http, async (options, token) =>
        {
            GlobalSettings = await _settings.UpdateAsync(s => s with
            {
                Launch = s.Launch with { GameFixes = options == new GameFixOptions() ? null : options }
            }, token);
        });
        if (await editor.OpenAsync(owner)) ShowToast(UiText.Get("已保存"));
    }

    internal async Task OpenDriveScanAsync(FrameworkElement owner)
    {
        var tab = ActiveSetupTab;
        if (SelectedInstance is { } selected) await FlushVersionEditsAsync(selected.Id);
        if (!ShowSettingsMainPage || ActiveSetupTab != tab || _lifetime.IsCancellationRequested) return;
        var scan = new DriveScanPanel(GameFolders, _instances, () => !IsGameRunning && !IsLaunching && !IsOperationBusy && !HasActiveDownloadTasks);
        if (!await scan.OpenAsync(owner) || scan.Choice is not { } found) return;
        if (!found.Java) { await ChangeGameDirectoryAsync(found.Path, DirectoryChange.Drop); return; }
        ManualJavaPathInput = found.Path;
        await ImportManualJavaAsync();
    }

    internal async Task OpenInstanceToolAsync(FrameworkElement owner, string task)
    {
        if (SelectedInstance is not { } target || IsOperationBusy || _lifetime.IsCancellationRequested) return;
        var tab = ActiveInstanceTab;
        var page = ActiveSubpage;
        bool Current() => ShowLaunchMainPage && ActiveInstanceTab == tab && ActiveSubpage == page &&
            owner.IsVisible && SelectedInstance?.Id == target.Id && !_lifetime.IsCancellationRequested;
        try
        {
            await FlushVersionEditsAsync(target.Id);
            if (!Current()) return;
            var item = await _instances.GetForContentAsync(target.Id, _lifetime.Token);
            var setup = await _setups.GetAsync(target.Id, _lifetime.Token);
            if (item is null || !Current()) return;
            switch (task)
            {
                case "server":
                    await new ServerBuildPanel(item, _content, _setups, setup, () => !IsGameRunning && !IsLaunching && !IsOperationBusy &&
                        !HasActiveDownloadTasks && SelectedInstance?.Id == item.Id).OpenAsync(owner);
                    break;
                case "pack":
                    if (await new PackChangesPanel(item, _content, _downloads, () => !IsGameRunning && !IsLaunching &&
                        !IsOperationBusy && !HasActiveDownloadTasks && SelectedInstance?.Id == item.Id).OpenAsync(owner))
                    {
                        await RescanInstancesAsync(_lifetime.Token);
                        ShowToast(UiText.Get("已保存"));
                    }
                    break;
                case "keys":
                    if (IsGameRunning || IsLaunching) { ShowToast(UiText.Get("请先退出游戏。"), true); break; }
                    var doc = await Task.Run(() => GameKeyBindings.Open(item.GameDirectory, allowMissing: true), _lifetime.Token);
                    if (Current() && await new KeysPanel(item, doc, Instances,
                        () => !IsGameRunning && !IsLaunching && !IsOperationBusy && !HasActiveDownloadTasks).OpenAsync(owner))
                        ShowToast(UiText.Get("已保存"));
                    break;
                case "fix":
                    if (await new GameFixPanel(item, _setups, setup.GameFixes, _http, GlobalSettings.Launch.GameFixes).OpenAsync(owner)) ShowToast(UiText.Get("已保存"));
                    break;
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { ShowToast(ex.Message, true); }
    }
}
