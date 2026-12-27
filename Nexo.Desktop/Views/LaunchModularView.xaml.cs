using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ButtonBase = System.Windows.Controls.Primitives.ButtonBase;
using System.Windows.Media;
using System.Windows.Threading;
using Nexo.Desktop.Controls;
using Nexo.Desktop.ViewModels;
using WpfListBox = System.Windows.Controls.ListBox;
using WpfUserControl = System.Windows.Controls.UserControl;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace Nexo.Desktop.Views;

public sealed partial class LaunchModularView : WpfUserControl
{
    private static readonly string[] TabOrder = ["overview", "setup", "install", "export", "saves", "mods", "resources", "servers"];
    private MainWindowViewModel? _vm;
    private int _lastTabIndex;
    private Guid? _lastVersion;
    private ScreenshotPanel? _viewer;

    private void OnInstanceTabVisible(object sender, DependencyPropertyChangedEventArgs e) =>
        WpfUiHelper.LoadVisibleTab(sender);

    // A background refresh may finish before this tab has ever been opened.
    private static WpfListBox? TabList(Border host, string name) =>
        (host.Child as FrameworkElement)?.FindName(name) as WpfListBox;

    internal WpfListBox? ModsListControl => TabList(ModsTabHost, nameof(ModsListControl));
    internal WpfListBox? SavesListControl => TabList(SavesTabHost, nameof(SavesListControl));
    internal WpfListBox? DatapacksListControl => TabList(SavesTabHost, nameof(DatapacksListControl));
    internal WpfListBox? ResourcesListControl => TabList(ResourcesTabHost, nameof(ResourcesListControl));

    public LaunchModularView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnWorkspaceSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || e.NewSize.Width <= 0) return;
        ArrangeHomeCards(e.NewSize.Width);
    }

    private void ArrangeHomeCards(double width)
    {
        var narrow = width < 564;
        var layout = _vm?.OverviewLayout ?? default;
        var order = _vm?.HomeSectionOrder ?? Core.Contracts.Settings.HomePreferences.DefaultOrder;
        Grid.SetRow(HomePlaySection, order.IndexOf('R') + 1);
        Grid.SetRow(HomeToolSection, order.IndexOf('T') + 1);
        Grid.SetRow(VersionStats, order.IndexOf('S') + 1);
        int details = order.IndexOf('D') + 1;
        Grid.SetRow(HomeDetailSection, details);
        HomeDetailSection.Margin = new Thickness(0, 0, 0, details < 4 && (layout.Details || layout.ShowSideCard) ? 12 : 0);
        var paired = layout.Details && layout.ShowSideCard;
        var stacked = narrow && paired;
        VersionTools.Rows = narrow ? 2 : 1;
        Grid.SetColumnSpan(RenameCard, narrow || !paired ? 3 : 1);
        Grid.SetColumn(QuickFoldersCard, narrow || !paired ? 0 : 2);
        Grid.SetColumnSpan(QuickFoldersCard, narrow || !paired ? 3 : 1);
        Grid.SetRow(QuickFoldersCard, stacked ? 1 : 0);
        QuickFoldersCard.Margin = new Thickness(0, stacked ? 12 : 0, 0, 0);
        foreach (Border card in VersionStats.Children)
            if (card.Child is System.Windows.Controls.Button button)
                button.Padding = narrow ? new Thickness(8, 10, 8, 10) : new Thickness(16, 14, 16, 14);
    }

    private void OnChooseVersion(object sender, RoutedEventArgs e)
    {
        WpfUiHelper.Post(() =>
        {
            if (_vm?.IsVersionSelectSubpage != true) return;
            VersionFilter.Focus();
            VersionFilter.SelectAll();
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void OnVersionSearchKey(object sender, WpfKeyEventArgs e)
    {
        if (e.Key != Key.Enter || _vm is not { IsVersionSelectSubpage: true } vm) return;
        e.Handled = true;
        if (!e.IsRepeat) vm.SelectFirstMatchingVersion();
    }

    private static bool IsVersionButton(DependencyObject? element)
    {
        while (element is Visual && element is not ListBoxItem)
        {
            if (element is ButtonBase) return true;
            element = VisualTreeHelper.GetParent(element);
        }
        return false;
    }

    private void OnVersionItemClick(object sender, MouseButtonEventArgs e)
    {
        if (_vm is not { IsVersionSelectSubpage: true } vm || e.OriginalSource is not DependencyObject source ||
            IsVersionButton(source) ||
            ItemsControl.ContainerFromElement(GameVersionList, source) is not ListBoxItem { DataContext: Core.Contracts.Instances.GameInstance item })
            return;
        e.Handled = true;
        vm.ChooseVersionAndReturnCommand.Execute(item);
    }

    private void OnVersionItemKey(object sender, WpfKeyEventArgs e)
    {
        if (_vm is not { IsVersionSelectSubpage: true } vm || e.Key != Key.Enter ||
            e.OriginalSource is ButtonBase) return;
        e.Handled = true;
        if (!e.IsRepeat) vm.ChooseVersionAndReturnCommand.Execute(GameVersionList.SelectedItem);
    }

    private void OnQuickDirectoryClosed(object? sender, EventArgs e)
    {
        if (sender is System.Windows.Controls.ComboBox { IsVisible: true, SelectedValue: string path } &&
            _vm is { } vm && !string.Equals(vm.GlobalMinecraftDir, path, StringComparison.OrdinalIgnoreCase) &&
            vm.UseQuickMinecraftDirectoryCommand.CanExecute(null))
            vm.UseQuickMinecraftDirectoryCommand.Execute(null);
    }

    private async void OnModGraph(object sender, RoutedEventArgs e)
    {
        if (_vm is { } vm) await vm.ShowModGraphAsync(this, (sender as FrameworkElement)?.DataContext as Core.Contracts.Content.ModEntry);
    }

    private async void OnInstanceTool(object sender, RoutedEventArgs e)
    {
        if (_vm is { } vm && sender is FrameworkElement { Tag: string task })
            await vm.OpenInstanceToolAsync(this, task);
    }

    private async void OnAddGamePatch(object sender, RoutedEventArgs e)
    {
        if (_vm is not { SelectedInstance: { } instance } vm) return;
        var dialog = new LauncherPicker(PickerMode.Open)
        {
            Title = (string)FindResource("Ui.PatchAdd"),
            Filter = "JAR / ZIP (*.jar, *.zip)|*.jar;*.zip"
        };
        if (await dialog.ShowAsync(this) == true && ReferenceEquals(vm, _vm) &&
            vm.SelectedInstance?.Id == instance.Id && vm.SelectedInstance.GameVersion == instance.GameVersion)
            vm.RequestGamePatch(dialog.FileName);
    }

    private void OnInstanceMenuOpening(object sender, ContextMenuEventArgs args)
    {
        if (_vm is not null && sender is FrameworkElement { DataContext: Nexo.Core.Contracts.Instances.GameInstance item })
            _vm.SelectedInstance = item;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm.ResourceListLoaded -= OnResourceListLoaded;
            _vm.InstanceListLoaded -= OnInstanceListLoaded;
            _vm.VersionRefreshStarted -= OnVersionRefreshStarted;
            _vm.VersionListRefreshed -= OnVersionListRefreshed;
            _vm.VersionFavoriteChanged -= OnVersionFavoriteChanged;
        }
        _vm = DataContext as MainWindowViewModel;
        if (_vm is not null)
        {
            ArrangeHomeCards(InstanceTabHost.ActualWidth);
            _lastVersion = _vm.SelectedInstanceId;
            _lastTabIndex = Array.IndexOf(TabOrder, _vm.ActiveInstanceTab);
            _vm.PropertyChanged += OnVmPropertyChanged;
            _vm.ResourceListLoaded += OnResourceListLoaded;
            _vm.InstanceListLoaded += OnInstanceListLoaded;
            _vm.VersionRefreshStarted += OnVersionRefreshStarted;
            _vm.VersionListRefreshed += OnVersionListRefreshed;
            _vm.VersionFavoriteChanged += OnVersionFavoriteChanged;
            NexoAnimator.PlayWidthCollapse(VersionListPane, VersionWorkspace, _vm.IsInstancePaneOpen, 252, 0);
        }
    }

    private void OnVersionRefreshStarted() => NexoAnimator.RotateRefresh(VersionRefreshIcon);

    private void OnVersionListRefreshed() => NexoAnimator.RefreshList(GameVersionList);

    private void OnVersionFavoriteChanged(Core.Contracts.Instances.GameInstance game)
    {
        if (!GameVersionList.IsVisible || NexoAnimator.IsReduced) return;
        // A favorite moves between groups. Wait for the destination row without realizing offscreen items.
        WpfUiHelper.Post(() =>
        {
            if (GameVersionList.ItemContainerGenerator.ContainerFromItem(game) is ListBoxItem { IsVisible: true } row &&
                FindStar(row) is { } star && ReferenceEquals(star.DataContext, game) && star.IsFilled == game.IsFavorite)
                star.Replay();
        }, DispatcherPriority.Loaded);

        static FavoriteStar? FindStar(DependencyObject parent)
        {
            if (parent is FavoriteStar star) return star;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); ++i)
                if (FindStar(VisualTreeHelper.GetChild(parent, i)) is { } found) return found;
            return null;
        }
    }

    private void OnResourceListLoaded() => WpfUiHelper.Post(() => NexoAnimator.PlayListReveal(ActiveLocalFiles));

    private void OnInstanceListLoaded() => WpfUiHelper.Post(() =>
    {
        if (_vm?.ActiveInstanceTab == "mods") NexoAnimator.PlayListReveal(ModsListControl);
        else if (_vm?.ActiveInstanceTab == "saves") NexoAnimator.PlayListReveal(SavesListControl);
    });

    private static ScrollViewer? FindLogScroll(DependencyObject parent)
    {
        if (parent is ScrollViewer scroll) return scroll;
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); ++i)
            if (FindLogScroll(System.Windows.Media.VisualTreeHelper.GetChild(parent, i)) is { } viewer) return viewer;
        return null;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not MainWindowViewModel vm) return;

        switch (e.PropertyName)
        {
            case nameof(MainWindowViewModel.OverviewLayout):
                ArrangeHomeCards(InstanceTabHost.ActualWidth);
                break;
            case nameof(MainWindowViewModel.IsEmbeddedModsOpen):
                if (vm.IsEmbeddedModsOpen)
                    _ = new ModInspectorPanel(vm).OpenAsync(this);
                else if (Window.GetWindow(this) is MainWindow { ActiveTool: ModInspectorPanel inspector })
                    inspector.Close();
                break;
            case nameof(MainWindowViewModel.IsResourcePreviewOpen):
                if (!vm.IsResourcePreviewOpen) _viewer?.Close();
                else WpfUiHelper.Post(async () =>
                {
                    if (!IsVisible || _viewer != null || _vm != vm || !vm.IsResourcePreviewOpen || vm.ResourcePreviewBitmap is not { } preview) return;
                    var files = vm.Resources.Where(r => r.Kind == Core.Contracts.Content.InstanceResourceKind.Screenshot).ToArray();
                    var index = Array.FindIndex(files, r => r.FilePath == vm.PreviewScreenshotPath);
                    try
                    {
                        if (index >= 0 && vm.SelectedInstance is { } version)
                            await (_viewer = new ScreenshotPanel(files, index, preview,
                                (remove, ct) => vm.RefreshScreenshotsAsync(version.Id, remove, ct), _listImages)).OpenAsync(this);
                    }
                    finally
                    {
                        _viewer = null;
                        vm.CloseResourcePreviewCommand.Execute(null);
                    }
                }, System.Windows.Threading.DispatcherPriority.Loaded);
                break;
            case nameof(MainWindowViewModel.LiveGameLogs):
            case nameof(MainWindowViewModel.AutoScrollGameLog):
                if (!vm.IsGameLogPanelOpen || vm.LiveGameLogs.Count == 0) break;
                var position = FindLogScroll(GameLogList)?.VerticalOffset ?? 0;
                WpfUiHelper.Post(() =>
                {
                    if (!GameLogList.IsVisible || FindLogScroll(GameLogList) is not { } scroll) return;
                    if (vm.AutoScrollGameLog) scroll.ScrollToEnd();
                    else scroll.ScrollToVerticalOffset(position);
                }, System.Windows.Threading.DispatcherPriority.Loaded);
                break;

            case nameof(MainWindowViewModel.SelectedInstanceId) when vm.SelectedInstanceId != _lastVersion:
                _lastVersion = vm.SelectedInstanceId;
                if (_lastVersion.HasValue && VersionHeading.IsVisible && !vm.IsVersionSelectSubpage)
                    NexoAnimator.PlayHorizontalSlideIn(VersionHeading, 9, 185);
                break;

            case nameof(MainWindowViewModel.IsInstancePaneOpen):
                NexoAnimator.PlayWidthCollapse(VersionListPane, VersionWorkspace, vm.IsInstancePaneOpen, 252);
                break;

            case nameof(MainWindowViewModel.ActiveInstanceTab):
                var nextIdx = Array.IndexOf(TabOrder, vm.ActiveInstanceTab);
                var dir = nextIdx >= 0 && _lastTabIndex >= 0 ? Math.Sign(nextIdx - _lastTabIndex) : 0;
                _lastTabIndex = nextIdx;
                WpfUiHelper.Post(() => NexoAnimator.PlayDirectionalTabSlide(InstanceTabHost, dir, durationMs: 230));
                break;

            case nameof(MainWindowViewModel.IsAccountSwitcherOpen) when vm.IsAccountSwitcherOpen:
                WpfUiHelper.Post(() =>
                {
                    if (!AccountSwitcherPopover.IsVisible) return;
                    AccountSwitcherPopover.BringIntoView(new Rect(0, 0, AccountSwitcherPopover.ActualWidth, 80));
                    NexoAnimator.PlaySpringPopIn(AccountSwitcherPopover, fromScale: 0.96, offsetY: -8, durationMs: 240);
                }, System.Windows.Threading.DispatcherPriority.Loaded);
                break;

            case nameof(MainWindowViewModel.IsMsLoginActive) when vm.IsMsLoginActive:
            case nameof(MainWindowViewModel.MsDeviceUserCode) when vm.MsDeviceUserCode.Length > 0:
            case nameof(MainWindowViewModel.HasMicrosoftHelp) when vm.HasMicrosoftHelp:
                WpfUiHelper.Post(() =>
                {
                    var panel = vm.HasMicrosoftHelp ? MicrosoftLoginHelp : MicrosoftLoginPrompt;
                    if (panel.IsVisible) panel.BringIntoView();
                }, System.Windows.Threading.DispatcherPriority.Loaded);
                break;

            case nameof(MainWindowViewModel.IsCrashBannerVisible) when vm.IsCrashBannerVisible:
                WpfUiHelper.Post(() => NexoAnimator.PlaySpringPopIn(CrashBannerCard, fromScale: 0.96, offsetY: -10, durationMs: 260));
                break;
        }
    }

    private async void OnAccountHeadChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Image image) return;
        image.Source = null;
        if (!image.IsVisible || _vm is not { } vm || image.DataContext is not Core.Contracts.Accounts.GameAccount account) return;
        var head = await vm.ReadAccountHeadAsync(account);
        if (image.IsVisible && ReferenceEquals(image.DataContext, account)) image.Source = head;
    }

    private async void OnCapeSelectorOpened(object? sender, EventArgs e)
    {
        if (_vm is { } vm) await vm.LoadCapePreviewsAsync();
    }

    private void OnCapeSelectorClosed(object? sender, EventArgs e) => _vm?.StopCapePreviews();

    private async void OnChooseSkinClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        var dlg = new LauncherPicker(PickerMode.Open) { Title = "选择 Minecraft 皮肤 PNG", Filter = "PNG 皮肤 (*.png)|*.png" };
        if (await dlg.ShowAsync(this) == true && !string.IsNullOrWhiteSpace(dlg.FileName))
            await vm.UploadMicrosoftSkinFromPathAsync(dlg.FileName);
    }

    private async void OnSaveSkinClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        var username = string.IsNullOrWhiteSpace(vm.SelectedGameAccount?.Username) ? "minecraft" : vm.SelectedGameAccount.Username;
        var dlg = new LauncherPicker(PickerMode.Save)
        {
            Title = "保存 Minecraft 皮肤",
            FileName = $"{username}-skin.png",
            DefaultExt = ".png",
            Filter = "PNG 图片 (*.png)|*.png"
        };
        if (await dlg.ShowAsync(this) == true && !string.IsNullOrWhiteSpace(dlg.FileName))
            await vm.SaveMicrosoftSkinToPathAsync(dlg.FileName);
    }

    private void OnRenameKeyDown(object sender, WpfKeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainWindowViewModel vm)
            vm.RenameSelectedInstanceCommand.Execute(null);
    }

    private void OnAddServerKeyDown(object sender, WpfKeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainWindowViewModel vm)
            vm.AddServerCommand.Execute(null);
    }

    private void OnCopySaveSeedClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm || vm.SelectedSaveDetails?.Seed is not { } seed) return;
        System.Windows.Clipboard.SetText(seed.ToString(CultureInfo.InvariantCulture));
        vm.ShowToast("世界种子已复制");
    }

    private async void OnImportSaveArchiveClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        var dlg = new LauncherPicker(PickerMode.Open)
        {
            Title = "导入 Minecraft 世界存档",
            Multiselect = true,
            Filter = "ZIP 存档 (*.zip)|*.zip"
        };
        if (await dlg.ShowAsync(this) == true)
        {
            foreach (var file in dlg.FileNames)
                await vm.ImportSaveArchiveAsync(file);
        }
    }

    private async void OnImportLocalModsClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        var dlg = new LauncherPicker(PickerMode.Open)
        {
            Title = "选择要添加的本地 Mod 文件",
            Multiselect = true,
            Filter = "Minecraft Mod (*.jar;*.litemod;*.disabled;*.old)|*.jar;*.litemod;*.jar.disabled;*.litemod.disabled;*.jar.old;*.litemod.old"
        };
        if (await dlg.ShowAsync(this) == true && dlg.FileNames.Length > 0)
            await vm.ImportDroppedFilesAsync(dlg.FileNames, this);
    }

    private async void OnExportModListClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm || vm.SelectedInstance is null) return;
        var dlg = new LauncherPicker(PickerMode.Save)
        {
            Title = "导出已安装 Mod 清单",
            FileName = $"{vm.SelectedInstance.Name}-mods",
            DefaultExt = ".txt",
            Filter = "文本清单 (*.txt)|*.txt|CSV 表格 (*.csv)|*.csv"
        };
        if (await dlg.ShowAsync(this) == true && !string.IsNullOrWhiteSpace(dlg.FileName))
            await vm.ExportModListSummaryToFileAsync(dlg.FileName);
    }

    private async void OnImportLocalResourcesClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        var dlg = new LauncherPicker(PickerMode.Open)
        {
            Title = "导入本地资源包 / 光影 / 投影文件",
            Multiselect = true,
            Filter = vm.ActiveResourceKind switch
            {
                "Screenshot" => "截图|*.png;*.jpg;*.jpeg;*.bmp;*.webp",
                "Schematic" => "投影|*.litematic;*.schem;*.schematic;*.nbt",
                _ => "Minecraft 资源 (*.zip)|*.zip"
            }
        };
        if (await dlg.ShowAsync(this) == true && dlg.FileNames.Length > 0)
            await vm.ImportDroppedFilesAsync(dlg.FileNames, this);
    }

    private void OnModsSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm || sender is not System.Windows.Controls.ListBox lb) return;
        vm.SetSelectedModsBatch(lb.SelectedItems.OfType<Nexo.Core.Contracts.Content.ModEntry>());
    }

    private void OnSelectAllModsClick(object sender, RoutedEventArgs e) => ModsListControl?.SelectAll();

    private void OnClearModSelectionClick(object sender, RoutedEventArgs e) => ModsListControl?.UnselectAll();

    private WpfListBox? ActiveLocalFiles => _vm?.IsSaveDatapacksOpen == true ? DatapacksListControl : ResourcesListControl;

    private void ArrangeResourceActions(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || sender is not Grid { Children.Count: 2 } grid ||
            grid.Children[1] is not FrameworkElement actions) return;
        var compact = e.NewSize.Width < (actions is WrapPanel ? 540 : 445);
        Grid.SetColumnSpan(grid.Children[0], compact ? 2 : 1);
        Grid.SetRow(actions, compact ? 1 : 0);
        Grid.SetColumn(actions, compact ? 0 : 1);
        Grid.SetColumnSpan(actions, compact ? 2 : 1);
        actions.HorizontalAlignment = System.Windows.HorizontalAlignment.Right;
        actions.Margin = new Thickness(0, compact ? 7 : 0, 0, 0);
    }

    private async void OpenShaderPanel(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: Nexo.Core.Contracts.Content.InstanceResourceEntry row } ||
            _vm is not { IsResShader: true, SelectedInstance: { } game } vm || !vm.Resources.Contains(row) ||
            Window.GetWindow(this) is not MainWindow owner || owner.ActiveDialog != null) return;
        var panel = new ShaderPackPanel(game, row);
        try
        {
            await panel.ShowAsync(owner);
            if (panel.Changed && vm.SelectedInstance?.Id == game.Id) await vm.RefreshShadersAsync();
        }
        catch (Exception) { vm.ShowToast("无法更新光影列表。", true); }
    }

    private void OnLocalFileMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || _vm is null ||
            sender is not FrameworkElement { DataContext: Nexo.Core.Contracts.Content.InstanceResourceEntry row }) return;
        var command = row.CanEnterFolder ? _vm.EnterSchematicFolderCommand :
            row.Kind == Nexo.Core.Contracts.Content.InstanceResourceKind.Screenshot ? _vm.PreviewResourceFileCommand : null;
        if (command?.CanExecute(row) != true) return;
        e.Handled = true;
        command.Execute(row);
    }

    private void OnResourceSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_vm is null || sender is not WpfListBox list || !ReferenceEquals(list, ActiveLocalFiles)) return;
        _vm.SetSelectedLocalFiles(list.SelectedItems.OfType<Nexo.Core.Contracts.Content.InstanceResourceEntry>());
    }

    private void OnSelectAllResourcesClick(object sender, RoutedEventArgs e) => ActiveLocalFiles?.SelectAll();
    private void OnClearResourceSelectionClick(object sender, RoutedEventArgs e) => ActiveLocalFiles?.UnselectAll();

    private async void OnImportDatapacksClick(object sender, RoutedEventArgs e)
    {
        if (_vm?.IsSaveDatapacksOpen != true) return;
        var dialog = new LauncherPicker(PickerMode.Open)
        {
            Title = "选择数据包", Filter = "数据包 (*.zip;*.zip.disabled)|*.zip;*.zip.disabled", Multiselect = true
        };
        if (await dialog.ShowAsync(this) == true) await _vm.ImportActiveDatapacksAsync(dialog.FileNames);
    }

    private async void OnExportResourcesClick(object sender, RoutedEventArgs e)
    {
        if (_vm?.SelectedInstance is not { } instance) return;
        var dialog = new LauncherPicker(PickerMode.Save)
        {
            Title = "导出已安装资源清单",
            FileName = instance.Name + (_vm.IsSaveDatapacksOpen ? "-数据包" : "-资源"),
            DefaultExt = ".txt", Filter = "文本清单 (*.txt)|*.txt|CSV 表格 (*.csv)|*.csv"
        };
        if (await dialog.ShowAsync(this) == true) await _vm.ExportLocalResourceListAsync(dialog.FileName);
    }
}
