using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using Nexo.Desktop.Controls;
using Nexo.Desktop.ViewModels;
using WpfUserControl = System.Windows.Controls.UserControl;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace Nexo.Desktop.Views;

public sealed partial class SettingsHubView : WpfUserControl
{
    private MainWindowViewModel? _vm;

    public SettingsHubView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private HomeSectionChoice? _draggedHomeSection;
    private double _dragOrigin;

    private void OnMoveHomeSection(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: HomeSectionChoice item } button)
            _vm?.MoveHomeSection(item.Key, item.Index + (button.Tag as string == "up" ? -1 : 1));
    }

    private void OnBeginHomeDrag(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: HomeSectionChoice item } handle || !handle.CaptureMouse()) return;
        _draggedHomeSection = item;
        _dragOrigin = e.GetPosition(this).Y;
        e.Handled = true;
    }

    private void OnHomeDrag(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is not FrameworkElement { IsMouseCaptured: true } handle || _draggedHomeSection == null) return;
        var dy = e.GetPosition(this).Y - _dragOrigin;
        handle.RenderTransform = new System.Windows.Media.TranslateTransform(0,
            Math.Clamp(dy, -_draggedHomeSection.Index * (handle.ActualHeight + 4), (3 - _draggedHomeSection.Index) * (handle.ActualHeight + 4)));
        handle.Opacity = .7;
    }

    private void OnEndHomeDrag(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { IsMouseCaptured: true } handle || _draggedHomeSection is not { } item) return;
        var delta = (int)Math.Round((e.GetPosition(this).Y - _dragOrigin) / (handle.ActualHeight + 4));
        handle.ReleaseMouseCapture();
        _vm?.MoveHomeSection(item.Key, Math.Clamp(item.Index + delta, 0, Core.Contracts.Settings.HomePreferences.DefaultOrder.Length - 1));
        e.Handled = true;
    }

    private void OnHomeDragLost(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _draggedHomeSection = null;
        if (sender is not FrameworkElement handle) return;
        handle.ClearValue(RenderTransformProperty);
        handle.ClearValue(OpacityProperty);
    }

    private async void OnGameFixes(object sender, RoutedEventArgs e)
    {
        if (_vm is { } vm) await vm.OpenGlobalFixesAsync(this);
    }

    private async void OnScanDrives(object sender, RoutedEventArgs e)
    {
        if (_vm is not null) await _vm.OpenDriveScanAsync(this);
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm is not null) _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm = DataContext as MainWindowViewModel;
        if (_vm is not null) _vm.PropertyChanged += OnVmPropertyChanged;
        SyncPassword();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.GlobalProxyPassword)) SyncPassword();
        if (e.PropertyName == nameof(MainWindowViewModel.ActiveSetupTab))
            WpfUiHelper.Post(() => NexoAnimator.PlaySlideFadeIn(SettingsTabHost, offsetY: 10, durationMs: 210));
    }

    private void OnSettingsTabVisible(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!WpfUiHelper.LoadVisibleTab(sender)) return;
        if (ReferenceEquals(sender, MiscTabHost)) SyncPassword();
    }

    private void SyncPassword()
    {
        if (MiscTabHost.Child is not FrameworkElement panel ||
            panel.FindName("ProxyPasswordInput") is not System.Windows.Controls.PasswordBox input) return;
        var value = _vm?.GlobalProxyPassword ?? "";
        if (input.Password != value) input.Password = value;
    }

    private void OnProxyPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_vm is not null && sender is System.Windows.Controls.PasswordBox input)
            _vm.GlobalProxyPassword = input.Password;
    }

    private void OnImportJavaKeyDown(object sender, WpfKeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainWindowViewModel vm)
            vm.ImportManualJavaCommand.Execute(null);
    }

    private async void OnChooseTitleImageClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm || vm.SavingTitleImage) return;
        var picker = new LauncherPicker(PickerMode.Open)
        {
            Title = UiText.Get("启动器标题"),
            Filter = UiText.Get("选择图片") + "|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp"
        };
        if (await picker.ShowAsync(this) == true) await vm.SetTitleImageAsync(picker.FileName);
    }

    private async void OnChooseBackgroundClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        var dlg = new LauncherPicker(PickerMode.Open)
        {
            Title = UiText.Get("选择启动器背景"),
            Filter = UiText.Get("图片或视频") + "|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif;*.mp4;*.wmv;*.m4v;*.avi;*.mov"
        };
        if (await dlg.ShowAsync(this) == true && !string.IsNullOrWhiteSpace(dlg.FileName))
            await vm.SetCustomBackgroundAsync(dlg.FileName);
    }

    private async void OnBrowseJavaClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        var dlg = new LauncherPicker(PickerMode.Open)
        {
            Title = "选择 Java 可执行文件",
            Filter = "Java 运行时 (javaw.exe;java.exe)|javaw.exe;java.exe|所有文件 (*.*)|*.*"
        };
        if (await dlg.ShowAsync(this) == true && !string.IsNullOrWhiteSpace(dlg.FileName))
        {
            vm.ManualJavaPathInput = dlg.FileName;
            vm.ImportManualJavaCommand.Execute(null);
        }
    }

    private async void OnFontListOpened(object sender, EventArgs e)
    {
        if (_vm is not null) await _vm.LoadSystemFontsAsync();
    }

    private void OnFolderMenu(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { ContextMenu: { } menu } target) return;
        menu.PlacementTarget = target;
        menu.IsOpen = true;
    }

    private void OnFolderMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.ContextMenu { PlacementTarget: FrameworkElement { Tag: MainWindowViewModel vm } } menu ||
            menu.Items[^1] is not System.Windows.Controls.MenuItem removal) return;
        var clear = vm.GameFolders is [{ Path: var path }] &&
            Core.Storage.MinecraftFolders.Comparer.Equals(path, Core.Storage.NexoPaths.DefaultMinecraftDirectory);
        removal.SetResourceReference(System.Windows.Controls.HeaderedItemsControl.HeaderProperty,
            clear ? "Ui.ClearGameFolder" : "Ui.RecycleGameFolder");
    }

    private (FrameworkElement Row, System.Windows.Point Origin)? _folderDrag;
    private const string FolderDragFormat = "Nexo.GameFolder";
    private object? _folderDragToken;

    private void OnFolderDragStart(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement row) _folderDrag = (row, e.GetPosition(this));
    }

    private void OnFolderMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) { _folderDrag = null; return; }
        if (_folderDrag is not { } pending || pending.Row != sender ||
            pending.Row.DataContext is not Core.Storage.MinecraftFolder source) return;
        var delta = e.GetPosition(this) - pending.Origin;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _folderDrag = null;
        _folderDragToken = source;
        try
        {
            var data = new System.Windows.DataObject(FolderDragFormat, source);
            System.Windows.DragDrop.DoDragDrop(pending.Row, data, System.Windows.DragDropEffects.Move);
        }
        finally { _folderDragToken = null; }
    }

    private void OnFolderDragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (_folderDragToken is null) return;
        e.Effects = System.Windows.DragDropEffects.Move;
        e.Handled = true;
    }

    private async void OnFolderDrop(object sender, System.Windows.DragEventArgs e)
    {
        if (_folderDragToken is not Core.Storage.MinecraftFolder source || _vm is not { } vm ||
            sender is not FrameworkElement { DataContext: Core.Storage.MinecraftFolder target }) return;
        e.Handled = true;
        e.Effects = System.Windows.DragDropEffects.Move;
        await vm.ReorderDirectoryAsync(source.Path, target.Path);
    }

    private async void OnBrowseMinecraftDirClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        var dlg = new LauncherPicker(PickerMode.Folder)
        {
            Title = "选择 Minecraft 游戏目录（.minecraft）"
        };
        if (await dlg.ShowAsync(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            vm.NewMinecraftDirectory = dlg.FolderName;
    }
}
