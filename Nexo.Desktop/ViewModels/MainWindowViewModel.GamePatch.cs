using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Instances;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private (GameInstance Instance, string Source)? _pendingGamePatch;
    private int _gamePatchRevision;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowGamePatchRequest))]
    private string _gamePatchRequest = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasGamePatch), nameof(GamePatchLabel))]
    private GamePatch? _installedGamePatch;
    public bool HasGamePatch => InstalledGamePatch is not null;
    public bool ShowGamePatchRequest => GamePatchRequest.Length > 0;
    public string GamePatchLabel => InstalledGamePatch is not { } patch ? "" :
        $"{patch.Name}（Minecraft {patch.GameVersion}）" +
        (SelectedInstance?.GameVersion == patch.GameVersion ? "" : " " + UiText.Get("版本不符，已停用"));

    internal void RequestGamePatch(string file)
    {
        if (!IsLaunchPage || !IsOverviewTab || SelectedInstance is not { } instance ||
            IsOperationBusy || _lifetime.IsCancellationRequested) return;
        CancelInstanceInstall();
        CancelDeleteInstance();
        _pendingGamePatch = (instance, file);
        GamePatchRequest = $"{instance.Name}（Minecraft {instance.GameVersion}）\n{Path.GetFileName(file)}";
    }

    [RelayCommand]
    private void CancelGamePatch()
    {
        _pendingGamePatch = null;
        GamePatchRequest = "";
    }

    [RelayCommand]
    private Task ConfirmGamePatchAsync()
    {
        if (_pendingGamePatch is not { } pending || pending.Instance.Id != SelectedInstance?.Id ||
            pending.Instance.GameVersion != SelectedInstance.GameVersion) return Task.CompletedTask;
        return ChangeGamePatchAsync(pending.Instance, pending.Source);
    }

    [RelayCommand]
    private Task RemoveGamePatchAsync() => SelectedInstance is { } instance && HasGamePatch
        ? ChangeGamePatchAsync(instance, null) : Task.CompletedTask;

    private async Task ChangeGamePatchAsync(GameInstance instance, string? file)
    {
        if (!IsLaunchPage || !IsOverviewTab ||
            SaveVersionSetupCommand.IsRunning || ResetVersionSetupCommand.IsRunning ||
            BeginCancellableOperation(UiText.Get("正在更新核心补丁…"), 10) is not { } request) return;
        CancelGamePatch();
        try
        {
            var result = await _instances.SetGamePatchAsync(instance, file, request.Token);
            if (SelectedInstance?.Id == instance.Id)
            {
                ++_gamePatchRevision;
                InstalledGamePatch = result;
            }
            ShowToast(UiText.Get(result is null ? "已移除核心补丁。" : "已添加核心补丁。"));
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { ShowToast(ex.Message, true); }
        finally { EndCancellableOperation(request); }
    }
}
