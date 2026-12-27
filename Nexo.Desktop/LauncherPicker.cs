using System.Windows;
using Nexo.Desktop.Views;

namespace Nexo.Desktop;

internal enum PickerMode { Open, Save, Folder }

internal sealed class LauncherPicker(PickerMode mode)
{
    internal PickerMode Mode => mode;
    internal string Title { get; init; } = "";
    internal string Filter { get; init; } = "";
    internal bool Multiselect { get; init; }
    internal bool AddExtension { get; init; } = true;
    internal bool OverwritePrompt { get; init; } = true;
    internal string DefaultExt { get; init; } = "";
    internal string InitialDirectory { get; set; } = "";
    internal string FileName { get; set; } = "";
    internal string[] FileNames { get; private set; } = [];
    internal string FolderName { get; private set; } = "";

    internal async Task<bool> ShowAsync(DependencyObject? source = null)
    {
        if ((source == null ? System.Windows.Application.Current?.MainWindow : Window.GetWindow(source)) is not MainWindow owner)
            return false;
        using var panel = new PickerPanel(this);
        var title = Title.Length > 0 ? Title : mode switch
        {
            PickerMode.Folder => "选择文件夹", PickerMode.Save => "保存", _ => "选择文件"
        };
        var card = new DialogCard(UiText.Get(title), panel, 744);
        panel.Card = card;
        if (!await owner.PresentDialog(card) || panel.Paths.Length == 0) return false;
        if (mode == PickerMode.Folder) FolderName = panel.Paths[0];
        else
        {
            FileNames = panel.Paths;
            FileName = FileNames[0];
        }
        return true;
    }
}
