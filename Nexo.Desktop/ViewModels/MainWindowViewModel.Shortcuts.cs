namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    // One outstanding keyboard refresh per page. A different page can still refresh
    // while the first is waiting for its network request to finish.
    private readonly HashSet<(string, string, string, string, string, string)> _refreshingPages = [];

    internal Task RefreshCurrentPageAsync()
    {
        if (_lifetime.IsCancellationRequested || ShowQuickDownload || IsLaunchPromptOpen ||
            IsInstallIsolationWarningVisible || IsDependencyPromptOpen)
            return Task.CompletedTask;
        var page = (ActivePage, ActiveSubpage, ActiveInstanceTab, ActiveSetupTab, DownloadCenterSection, DownloadCategory);
        if (!_refreshingPages.Add(page)) return Task.CompletedTask;
        return RunPageTaskAsync(async () =>
        {
            try
            {
                if (IsVersionSelectSubpage) await RefreshInstancesAsync(_lifetime.Token);
                else if (IsGameInstallSubpage) await RefreshGameInstallLoadersAsync();
                else if (IsResourceDetailSubpage) await ReloadResourceFilesAsync();
                else if (ShowDownloadMainPage)
                {
                    if (IsManualDownloadSection) await RefreshManualDownloadsAsync();
                    else if (IsDownloadResourcesSection)
                    {
                        if (IsDlGameCore) await RefreshGameVersionGroupsAsync();
                        else await RefreshDownloadsAsync();
                    }
                }
                else if (ShowLaunchMainPage)
                {
                    if (IsInstallTab) await RefreshInstanceInstallLoadersAsync();
                    else if (IsSavesTab || IsModsTab || IsResourcesTab || IsExportTab || IsServersTab)
                        await LoadSelectedInstanceDetailsAsync();
                    else if (ShowLaunchOverview) await RefreshInstancesAsync(_lifetime.Token);
                }
                else if (ShowNewsMainPage) await RefreshLauncherNewsAsync();
                else if (ShowSettingsMainPage && IsSetupLog) await RefreshLogsAsync();
                else if (ShowSettingsMainPage && IsSetupJava) await RefreshSettingsAuxAsync();
            }
            finally { _refreshingPages.Remove(page); }
        });
    }

    // Keyboard launch never terminates a game or accepts a pending confirmation.
    internal bool TryLaunchShortcut()
    {
        if (!ShowLaunchMainPage || IsInSubpage || !ShowLaunchOverview || IsAccountSwitcherOpen ||
            ShowOperationPanel || IsConfirmDeleteOpen || ShowGamePatchRequest ||
            !string.IsNullOrEmpty(InstanceInstallConfirmation) || IsLaunching || SelectedGameSession.HasValue)
            return false;
        if (SelectedInstance is null)
        {
            JumpToAutoInstallDownload();
        }
        else if (LaunchOrStopGameCommand.CanExecute(null)) LaunchOrStopGameCommand.Execute(null);
        return true;
    }

    // Resolve the frontmost action first. Never commit a destructive choice on Back.
    internal bool TryBack(bool mouse = false)
    {
        if (IsLaunchPromptOpen) { if (!mouse) DeclineLaunchPrompt(); }
        else if (ShowQuickDownload) CancelQuickDownload();
        else if (IsResourceDetailSubpage && (IsCheckingDependencies || IsDependencyPromptOpen)) CancelDependencyCheck();
        else if (IsGameInstallSubpage && IsInstallIsolationWarningVisible) CancelInstallWithoutIsolation();
        else if (ShowDownloadMainPage && ShowFavoriteBatch) CancelFavoriteBatch();
        else if (ShowSettingsMainPage && ShowDirectoryRemoval) CancelDirectoryRemoval();
        else if (ShowSettingsMainPage && ShowDirectoryEdit) CancelDirectoryEdit();
        else if (ShowSettingsMainPage && ShowSettingsImport) CancelSettingsImport();
        else if (ShowSettingsMainPage && ConfirmingLogCleanup) CancelLogCleanup();
        else if (ShowToolsMainPage && ShowShortcutOptions) ShowShortcutOptions = false;
        else if (ShowLaunchMainPage && IsResourcePreviewOpen) CloseResourcePreview();
        else if (ShowLaunchMainPage && IsSaveDetailsOpen) CloseSaveDetails();
        else if (ShowLaunchMainPage && IsEmbeddedModsOpen) CloseEmbeddedMods();
        else if (ShowLaunchMainPage && ConfirmingServerRemoval) CancelDeleteServer();
        else if (ShowLaunchMainPage && IsEditingServer) CancelEditServer();
        else if (ShowLaunchMainPage && ShowModDeleteConfirm) CancelModDelete();
        else if (ShowLaunchMainPage && ShowResourceDeleteConfirm) CancelResourceDelete();
        else if (ShowLaunchMainPage && ShowSaveConfirmation) CancelSaveAction();
        else if (ShowLaunchMainPage && IsSaveDatapacksOpen) CloseSaveDatapacks();
        else if (ShowLaunchMainPage && IsResourcesTab && IsResSchematic && HasSchematicParent) _ = LeaveSchematicFolderAsync();
        else if (ShowLaunchMainPage && ShowGamePatchRequest) CancelGamePatch();
        else if (ShowLaunchMainPage && IsConfirmDeleteOpen) CancelDeleteInstance();
        else if (ShowLaunchMainPage && !string.IsNullOrEmpty(InstanceInstallConfirmation)) CancelInstanceInstall();
        else if (ShowLaunchMainPage && IsAccountSwitcherOpen)
        {
            if (PendingAccountRemoval is not null) CancelAccountRemoval();
            else if (IsRenamingPlayer) ClosePlayerRename();
            else if (IsMsLoginActive) CancelMicrosoftLogin();
            else IsAccountSwitcherOpen = false;
        }
        else if (ShowLaunchMainPage && IsGameLogPanelOpen && IsOverviewTab) IsGameLogPanelOpen = false;
        else if (ShowLaunchMainPage && IsCrashBannerVisible && ShowLaunchOverview) DismissCrashBanner();
        else if (IsInSubpage) GoBackSubpage();
        else if (ShowLaunchMainPage && !ShowLaunchOverview) ActiveInstanceTab = "overview";
        else return false;
        return true;
    }
}
