using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using Nexo.Desktop.Controls;
using Nexo.Core.Contracts.Downloads;
using Nexo.Desktop.ViewModels;
using WpfUserControl = System.Windows.Controls.UserControl;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace Nexo.Desktop.Views;

public sealed partial class DownloadHubView : WpfUserControl
{
    private static readonly string[] CatOrder = ["GameCore", "Mod", "Modpack", "DataPack", "ResourcePack", "Shader", "World", "Favorites"];
    private MainWindowViewModel? _vm;
    private int _lastCatIdx;

    public DownloadHubView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm.DownloadListLoaded -= OnResultsLoaded;
        }
        _vm = DataContext as MainWindowViewModel;
        if (_vm is not null)
        {
            _lastCatIdx = Array.IndexOf(CatOrder, _vm.DownloadCategory);
            _vm.PropertyChanged += OnVmPropertyChanged;
            _vm.DownloadListLoaded += OnResultsLoaded;
        }
    }

    private void OnFavoriteSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (e.OriginalSource == ResultsList && _vm is { IsDlFavorites: true })
            _vm.SetFavoriteSelection(ResultsList.SelectedItems.OfType<ResourceSearchItem>());
    }

    private void OnSelectAllFavorites(object sender, RoutedEventArgs e) => ResultsList.SelectAll();
    private void OnClearFavoriteSelection(object sender, RoutedEventArgs e) => ResultsList.UnselectAll();

    private void OnResultsLoaded()
    {
        if (ResultsList.Items.Count > 0) ResultsList.ScrollIntoView(ResultsList.Items[0]);
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not MainWindowViewModel vm) return;
        if (e.PropertyName == nameof(MainWindowViewModel.IsLoadingGameVersions) && !vm.IsLoadingGameVersions)
            NexoAnimator.RefreshList(GameCatalogue);
        if (e.PropertyName == nameof(MainWindowViewModel.ManualItems) && vm.ManualItems.Count > 0)
            WpfUiHelper.Post(() => NexoAnimator.PlayListReveal(ManualList), System.Windows.Threading.DispatcherPriority.Loaded);
        if (e.PropertyName == nameof(MainWindowViewModel.DownloadCenterSection))
            WpfUiHelper.Post(() => NexoAnimator.PlaySlideFadeIn(vm.IsManualDownloadSection ? ManualDownloads :
                vm.IsDownloadResourcesSection ? DownloadTabBody : null), System.Windows.Threading.DispatcherPriority.Loaded);
        if (e.PropertyName == nameof(MainWindowViewModel.DownloadCategory))
        {
            var next = Array.IndexOf(CatOrder, vm.DownloadCategory);
            var dir = next >= 0 && _lastCatIdx >= 0 ? Math.Sign(next - _lastCatIdx) : 0;
            _lastCatIdx = next;
            WpfUiHelper.Post(() => NexoAnimator.PlayDirectionalTabSlide(DownloadTabBody, dir, durationMs: 210));
        }
    }

    private void OnSearchKeyDown(object sender, WpfKeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainWindowViewModel vm)
            vm.RefreshDownloadsCommand.Execute(null);
    }

    private async void OnSaveManualClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm || sender is not FrameworkElement { DataContext: ManualDownloadItem item } button)
            return;
        if (button.Tag is "server")
            item = item with { IsServer = true, Title = $"Minecraft {item.GameVersion} 服务端", FileName = $"server-{item.GameVersion}.jar" };
        if (item.IsClient)
        {
            var folder = new LauncherPicker(PickerMode.Folder) { Title = $"选择 Minecraft {item.GameVersion} 的保存目录" };
            if (await folder.ShowAsync(this) == true)
                await vm.SaveManualDownloadAsync(item, folder.FolderName);
        }
        else
        {
            var dlg = new LauncherPicker(PickerMode.Save)
            {
                Title = $"保存 {item.Title}", FileName = item.FileName, Filter = "Java 文件 (*.jar)|*.jar",
                OverwritePrompt = true, DefaultExt = ".jar", AddExtension = true
            };
            if (await dlg.ShowAsync(this) == true)
                await vm.SaveManualDownloadAsync(item, dlg.FileName);
        }
    }

    private async void OnImportLocalModpackClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        var dlg = new LauncherPicker(PickerMode.Open)
        {
            Title = "选择本地整合包文件（.mrpack / CurseForge .zip / MultiMC .zip）",
            Filter = "整合包 (*.mrpack;*.zip)|*.mrpack;*.zip"
        };
        if (await dlg.ShowAsync(this) == true && !string.IsNullOrWhiteSpace(dlg.FileName))
            await vm.ImportLocalModpackFromPathAsync(dlg.FileName, this);
    }
}
