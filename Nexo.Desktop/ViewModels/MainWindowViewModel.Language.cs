using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Nexo.Core.Configuration;
using Nexo.Core.Contracts.Settings;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    [ObservableProperty] private LanguageOption[] _uiLanguageOptions = [];
    [ObservableProperty] private LanguageOption[] _formatCultureOptions = [];
    [ObservableProperty] private string? _uiLanguageCode;
    [ObservableProperty] private string? _formatCultureCode;
    private bool _updatingLanguage;
    private int _languageRevision;

    public string FormatExample => DateTime.Now.ToString("f", UiText.Format) + "　　　" + 12345.67.ToString("N2", UiText.Format);

    private void SyncLanguageSettings(GlobalSettings settings)
    {
        _updatingLanguage = true;
        try
        {
            var previousLanguage = UiText.LanguageCode;
            UiText.Apply(settings.Language, settings.FormatCulture);
            if (previousLanguage != UiText.LanguageCode && !_versionManifest.IsDefaultOrEmpty)
            {
                var expanded = GameVersionGroups.ToDictionary(group => group.Key, group => group.IsExpanded);
                RebuildGameVersionGroups(_versionManifest);
                foreach (var group in GameVersionGroups)
                    if (expanded.TryGetValue(group.Key, out var state)) group.IsExpanded = state;
                ApplyGameVersionSearchFilter();
                if (IsGameInstallPageOpen && _versionIndex.FirstOrDefault(item => item.Id == GameInstallTargetVersion) is { } target)
                    GameInstallTargetReleaseDate = target.Description;
            }
            UiLanguageOptions =
            [
                new(LauncherLanguage.Auto, UiText.Text("跟随系统（{0}）", LauncherLanguage.Resolve(null).DisplayName)),
                .. LauncherLanguage.Supported
            ];
            var options = new List<LanguageOption>
            {
                new(LauncherLanguage.Auto, UiText.Get("跟随系统区域格式")),
                new(LauncherLanguage.FollowLanguage, UiText.Get("跟随显示语言"))
            };
            foreach (var lang in LauncherLanguage.Supported)
                options.Add(new(lang.Code, CultureInfo.GetCultureInfo(lang.Code).NativeName));
            var format = LauncherLanguage.NormalizeFormat(settings.FormatCulture);
            if (options.All(x => x.Code != format)) options.Add(new(format, CultureInfo.GetCultureInfo(format).NativeName));
            FormatCultureOptions = options.ToArray();
            UiLanguageCode = LauncherLanguage.Normalize(settings.Language);
            FormatCultureCode = format;
            // Updating ItemsSource can temporarily clear SelectedValue on a live ComboBox.
            OnPropertyChanged(nameof(UiLanguageCode));
            OnPropertyChanged(nameof(FormatCultureCode));
            OnPropertyChanged(nameof(FormatExample));
            OnPropertyChanged(nameof(SubpageTitle));
            OnPropertyChanged(nameof(InstancePaneToggleText));
            foreach (var section in VersionSections) section.UpdateLanguage();
            foreach (var slot in GameInstallLoaders) slot.RefreshLanguage();
            foreach (var slot in InstanceInstallLoaders) slot.RefreshLanguage();
            OnPropertyChanged(nameof(InstanceInstallActionLabel));
            OnPropertyChanged(nameof(SelectedInstanceFavoriteLabel));
            OnPropertyChanged(nameof(SelectedResourceFavoriteLabel));
            OnPropertyChanged(nameof(EmptyVersionTitle));
            NotifyResourceTarget();
            OnPropertyChanged(nameof(SelectedResourceDependenciesLabel));
            OnPropertyChanged(nameof(InstanceOverviewSummary));
            OnPropertyChanged(nameof(GamePatchLabel));
            OnPropertyChanged(nameof(EmptyVersionMessage));
            OnPropertyChanged(nameof(VerInitialMemoryLabel));
            OnPropertyChanged(nameof(GameAccountName));
            OnPropertyChanged(nameof(SelectedAccountSubtitle));
            OnPropertyChanged(nameof(MicrosoftHelpLabel));
            OnPropertyChanged(nameof(MicrosoftHelpText));
            foreach (var cape in MicrosoftCapeOptions) cape.RefreshName();
            OnPropertyChanged(nameof(SaveSortButtonLabel));
            OnPropertyChanged(nameof(CustomBackgroundLabel));
            OnPropertyChanged(nameof(AnimationRateLabel));
            OnPropertyChanged(nameof(GameLogLimitLabel));
            OnPropertyChanged(nameof(SelectedInstanceSubtitle));
            OnPropertyChanged(nameof(SelectedModsBatchLabel));
            OnPropertyChanged(nameof(DownloadPageLabel));
            OnPropertyChanged(nameof(DownloadBandwidthLimitLabel));
            OnPropertyChanged(nameof(ModSortButtonLabel));
            OnPropertyChanged(nameof(LocalFileSelectionLabel));
            OnPropertyChanged(nameof(LocalFileCountLabel));
            OnPropertyChanged(nameof(ResourceEmptyLabel));
            OnPropertyChanged(nameof(BackupUsage));
            OnPropertyChanged(nameof(ServerRefreshLabel));
            OnPropertyChanged(nameof(LaunchCountText));
            UpdateLaunchButton();
            foreach (var task in DownloadTasks) task.RefreshLabels();
            RefreshDownloadSummary();
        }
        finally { _updatingLanguage = false; }
    }

    partial void OnUiLanguageCodeChanged(string? value) => QueueLanguageChange();
    partial void OnFormatCultureCodeChanged(string? value) => QueueLanguageChange();

    private void QueueLanguageChange()
    {
        if (_updatingLanguage || _syncingSettings || UiLanguageCode == null || FormatCultureCode == null) return;
        _ = SaveLanguageAsync(++_languageRevision, UiLanguageCode, FormatCultureCode);
    }

    private async Task SaveLanguageAsync(int revision, string language, string format)
    {
        try
        {
            // Do not rebuild the item source in the middle of a selection change.
            await Task.Yield();
            if (revision != _languageRevision) return;
            var updated = await _settings.UpdateAsync(current => current with { Language = language, FormatCulture = format });
            if (revision != _languageRevision) return;
            GlobalSettings = updated;
            SyncLanguageSettings(updated);
            ShowToast(UiText.Get("语言设置已更新"));
        }
        catch (Exception ex)
        {
            if (revision != _languageRevision) return;
            SyncLanguageSettings(GlobalSettings);
            ShowToast(ex.Message, isError: true);
        }
    }
}
