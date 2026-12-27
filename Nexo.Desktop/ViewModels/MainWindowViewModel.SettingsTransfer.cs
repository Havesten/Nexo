using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Configuration;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Storage;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private string? _settingsImportJson;
    private int _settingsImportRevision;
    [ObservableProperty] private bool _showSettingsImport;
    [ObservableProperty] private bool _includeLaunchCommands;
    [ObservableProperty] private bool _showImportedCommands;
    [ObservableProperty] private string _settingsImportSummary = "";
    [ObservableProperty] private string _importedLaunchText = "";

    internal async Task PreviewSettingsImportAsync(string path)
    {
        CancelSettingsImport();
        var revision = _settingsImportRevision;
        // Keep the exact text shown for review. Changing the file on disk after
        // previewing must not change what the user approves.
        var json = await File.ReadAllTextAsync(path, Encoding.UTF8, _lifetime.Token);
        var saved = await _settings.GetAsync(_lifetime.Token);
        var preview = GlobalSettingsService.ImportPortable(json, saved, includeLaunchCommands: true);
        if (revision != _settingsImportRevision || !IsSettingsPage || !IsSetupMisc) return;

        var proxy = preview.Network.ProxyMode == ProxyMode.Custom
            ? preview.Network.ProxyAddress : preview.Network.ProxyMode.ToString();
        SettingsImportSummary = UiText.Text("导入 {0}？游戏目录 {1}，代理 {2}。保留本机账号。",
            Path.GetFileName(path), preview.Download.DefaultMinecraftDirectory, proxy ?? "—");
        var proposed = preview.Launch;
        var current = saved.Launch;
        var commands = new List<string>();
        if (proposed.PreLaunchCommand != current.PreLaunchCommand || proposed.WaitPreLaunchCommand != current.WaitPreLaunchCommand)
            commands.Add($"{UiText.Get("启动前执行命令")}：{proposed.PreLaunchCommand}");
        if (proposed.DefaultJvmPrefixArgs != current.DefaultJvmPrefixArgs)
            commands.Add($"{UiText.Get("JVM 参数")}：{proposed.DefaultJvmPrefixArgs}");
        if (proposed.DefaultGameSuffixArgs != current.DefaultGameSuffixArgs)
            commands.Add($"{UiText.Get("游戏参数")}：{proposed.DefaultGameSuffixArgs}");
        ImportedLaunchText = string.Join(Environment.NewLine, commands);
        ShowImportedCommands = commands.Count > 0;
        _settingsImportJson = json;
        ShowSettingsImport = true;
    }

    [RelayCommand]
    private void CancelSettingsImport()
    {
        ++_settingsImportRevision;
        _settingsImportJson = null;
        ShowSettingsImport = false;
        ShowImportedCommands = false;
        IncludeLaunchCommands = false;
        SettingsImportSummary = ImportedLaunchText = "";
    }

    [RelayCommand]
    private async Task ConfirmSettingsImportAsync()
    {
        if (!ShowSettingsImport || _settingsImportJson is not { } json) return;
        var commands = ShowImportedCommands && IncludeLaunchCommands;
        var revision = _settingsImportRevision;
        await _directoryChangeGate.WaitAsync();
        try
        {
            if (revision != _settingsImportRevision) return;
            await FlushWindowPreferencesAsync();
            var current = await _settings.GetAsync(_lifetime.Token);
            var preview = GlobalSettingsService.ImportPortable(json, current, commands);
            await Task.Run(() => NexoPaths.EnsureMinecraftStructure(preview.Download.DefaultMinecraftDirectory), _lifetime.Token);
            if (revision != _settingsImportRevision) return;
            CancelSettingsImport();
            _languageRevision++;
            GlobalSettings = await _settings.UpdateAsync(latest =>
                GlobalSettingsService.ImportPortable(json, latest, commands), _lifetime.Token);
            SyncFromGlobalSettings(GlobalSettings);
            ApplyDownloadPreferences();
            await LoadCustomBackgroundAsync(GlobalSettings.Appearance.CustomBackgroundPath);
            await ResetInstanceFiltersAsync();
            ShowToast(UiText.Get("已导入全局设置。"));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { ShowToast($"导入设置失败：{ex.Message}", isError: true); }
        finally { _directoryChangeGate.Release(); }
    }
}
