using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Content;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private (Guid Instance, string Path, string Action)? _pendingSave;
    [ObservableProperty] private bool _showSaveConfirmation;
    [ObservableProperty] private string _saveActionQuestion = "";
    [ObservableProperty] private string _saveActionLabel = "";

    [RelayCommand]
    private void CopySave(WorldSaveEntry? save)
    {
        if (save is null || !Directory.Exists(save.DirectoryPath)) return;
        try
        {
            System.Windows.Clipboard.SetFileDropList(new System.Collections.Specialized.StringCollection { save.DirectoryPath });
            ShowToast($"已复制「{save.Name}」的存档文件夹，可粘贴到其他实例");
        }
        catch (Exception ex) { ShowToast($"复制存档失败，{ex.Message}", true); }
    }

    [RelayCommand]
    private async Task PasteSaveAsync()
    {
        if (!IsSavesTab) return;
        try
        {
            var folders = System.Windows.Clipboard.GetFileDropList().Cast<string>().Where(Directory.Exists).ToArray();
            if (folders.Length == 0) { ShowToast("请先复制世界存档文件夹。", true); return; }
            await ImportSaveFoldersAsync(folders);
        }
        catch (Exception ex) { ShowToast($"粘贴存档失败，{ex.Message}", true); }
    }

    private async Task ImportSaveFoldersAsync(string[] folders)
    {
        if (SelectedInstance is not { } target || folders.Length == 0) return;
        if (BeginCancellableOperation("正在导入存档…", 0) is not { } cts) return;
        var completed = 0;
        try
        {
            foreach (var folder in folders)
            {
                OperationStage = $"正在导入「{Path.GetFileName(folder)}」";
                await _content.ImportSaveFolderAsync(target.Id, folder, cts.Token);
                OperationPercent = ++completed * 100d / folders.Length;
            }
            ShowToast($"已导入 {completed} 个存档至「{target.Name}」");
        }
        catch (OperationCanceledException) { ShowToast($"已取消，已导入 {completed} 个存档"); }
        catch (Exception ex) { ShowToast($"已导入 {completed} 项，{ex.Message}", true); }
        finally
        {
            EndCancellableOperation(cts);
            if (completed > 0 && SelectedInstance?.Id == target.Id)
            {
                await RescanInstancesAsync();
                if (SelectedInstance?.Id == target.Id) await LoadSelectedInstanceDetailsAsync();
            }
        }
    }

    private void AskSaveAction(string path, string action, string question, string label)
    {
        if (SelectedInstance is not { } instance) return;
        _pendingSave = (instance.Id, path, action);
        SaveActionQuestion = question;
        SaveActionLabel = label;
        ShowSaveConfirmation = true;
    }

    [RelayCommand]
    private void DeleteSave(WorldSaveEntry? save)
    {
        if (save is not null) AskSaveAction(save.DirectoryPath, "delete", $"将存档「{save.Name}」移至回收站？", "移至回收站");
    }

    [RelayCommand]
    private void DeleteSaveBackup(SaveBackupEntry? backup)
    {
        if (backup is not null) AskSaveAction(backup.FilePath, "backup", $"永久删除备份「{backup.Name}」？", "删除备份");
    }

    [RelayCommand]
    private void RestoreSave(SaveBackupEntry? backup)
    {
        if (backup is not null) AskSaveAction(backup.FilePath, "restore",
            $"恢复「{backup.Name}」？同名的现有存档会保留为单独副本。", "恢复存档");
    }

    [RelayCommand]
    private void CancelSaveAction()
    {
        ShowSaveConfirmation = false;
        _pendingSave = null;
    }

    [RelayCommand]
    private async Task ConfirmSaveActionAsync()
    {
        var request = _pendingSave;
        CancelSaveAction();
        if (request is not { } item || SelectedInstance?.Id != item.Instance || !IsSavesTab) return;
        if (BeginCancellableOperation("正在处理存档…", 5) is not { } cts) return;
        try
        {
            switch (item.Action)
            {
                case "delete":
                    await _content.DeleteSaveAsync(item.Instance, item.Path, cts.Token);
                    ShowToast("存档已移至回收站");
                    break;
                case "restore":
                    await _content.RestoreSaveAsync(item.Instance, item.Path, cts.Token);
                    ShowToast("存档已恢复");
                    break;
                case "backup":
                    await _content.DeleteSaveBackupAsync(item.Instance, item.Path, cts.Token);
                    ShowToast("备份已删除");
                    break;
            }
            if (SelectedInstance?.Id != item.Instance) return;
            await RescanInstancesAsync();
            if (SelectedInstance?.Id == item.Instance) await LoadSelectedInstanceDetailsAsync();
        }
        catch (OperationCanceledException) { ShowToast("已取消存档操作"); }
        catch (Exception ex) { ShowToast($"存档操作失败，{ex.Message}", true); }
        finally { EndCancellableOperation(cts); }
    }
}
