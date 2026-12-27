using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Storage;
using Nexo.Desktop.Controls;
using Nexo.Desktop.ViewModels;
using WpfDragEventArgs = System.Windows.DragEventArgs;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace Nexo.Desktop.Views;

public sealed partial class MainWindow : Window
{
    private sealed record PersistedWindowState(double Left, double Top, double Width, double Height, bool IsMaximized);

    private MainWindowViewModel? _vm;
    private PostLaunchAction? _appliedLaunchAction;
    private WindowState _beforeLaunch = WindowState.Normal;
    private bool _pageAnimationQueued;
    private FrameworkElement? _returnTarget;
    private readonly DispatcherTimer _memoryTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private bool _updatingMemory;

    public MainWindow()
    {
        UiText.EnsureInitialized();
        InitializeComponent();
        ViewLaunch.LaunchBottomBar.Reselected += ReturnToTab;
        AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler(OnNavigationClick));
        RestoreWindowBounds();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnWindowLoaded;
        Closing += OnWindowClosing;
        Activated += OnWindowActivated;
        SourceInitialized += (_, _) =>
        {
            ApplyWindowOpacity();
            ((HwndSource)PresentationSource.FromVisual(this)).AddHook(GuardModalWindow);
        };
        StateChanged += OnWindowStateChanged;
        _memoryTimer.Tick += RefreshMemory;
        Loaded += (_, _) => UpdateMemoryTimer();
        IsVisibleChanged += (_, _) => UpdateMemoryTimer();
        WallpaperLayer.SizeChanged += (_, _) => RefreshWallpaperBrush();
        IsVisibleChanged += (_, _) => UpdateVideoPlayback();
        Closed += (_, _) =>
        {
            _memoryTimer.Stop();
            _vm?.SetVersionListVisible(false);
            CloseWallpaperVideo();
            if (_vm is not null)
            {
                _vm.PropertyChanged -= OnVmPropertyChanged;
                _vm.SubpageReturned -= OnSubpageReturned;
            }
        };
        Shell.PreviewGotKeyboardFocus += (_, e) =>
        {
            if (ActiveDialog != null) e.Handled = true;
        };
        PreviewKeyDown += OnPreviewKeyDown;
        KeyDown += OnWindowKeyDown;
        PreviewMouseDown += OnPreviewMouseDown;
        DragOver += OnWindowDragOver;
        Drop += OnWindowDrop;
    }

    private static string WindowStatePath => Path.Combine(NexoPaths.DataRoot, "window-state.json");

    private void RestoreWindowBounds()
    {
        try
        {
            if (!LauncherStore.Exists(WindowStatePath)) return;
            var state = JsonSerializer.Deserialize<PersistedWindowState>(LauncherStore.Read(WindowStatePath)!);
            if (state is null) return;

            var vLeft = SystemParameters.VirtualScreenLeft;
            var vTop = SystemParameters.VirtualScreenTop;
            var vWidth = SystemParameters.VirtualScreenWidth;
            var vHeight = SystemParameters.VirtualScreenHeight;

            var minimumWidth = MinWidth > 0 ? MinWidth : 900;
            var minimumHeight = MinHeight > 0 ? MinHeight : 600;
            var w = Math.Clamp(state.Width, minimumWidth, Math.Max(minimumWidth, vWidth));
            var h = Math.Clamp(state.Height, minimumHeight, Math.Max(minimumHeight, vHeight));
            var intersects = state.Left + w > vLeft + 120 && state.Left < vLeft + vWidth - 120
                          && state.Top >= vTop - 8 && state.Top < vTop + vHeight - 40;
            if (intersects)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = state.Left;
                Top = state.Top;
                Width = w;
                Height = h;
            }
            if (state.IsMaximized)
                WindowState = WindowState.Maximized;
        }
        catch { }
    }

    internal static bool HasReachableCaption(Rect bounds, Rect workArea)
    {
        var caption = Rect.Intersect(new Rect(bounds.Left, bounds.Top, bounds.Width, 44), workArea);
        return caption.Width >= 120 && caption.Height >= 30;
    }

    private void EnsureReachableCaption()
    {
        if (WindowState != WindowState.Normal || PresentationSource.FromVisual(this)?.CompositionTarget is not { } target) return;
        // Check real work areas, including gaps in multi-monitor layouts. Use
        // physical coordinates for the intersection and convert back only to move.
        var origin = PointToScreen(default);
        var size = target.TransformToDevice.Transform(new Vector(ActualWidth, ActualHeight));
        var window = new Rect(origin.X, origin.Y, size.X, size.Y);
        foreach (var screen in System.Windows.Forms.Screen.AllScreens)
        {
            var r = screen.WorkingArea;
            if (HasReachableCaption(window, new Rect(r.X, r.Y, r.Width, r.Height))) return;
        }
        var area = SystemParameters.WorkArea;
        Width = Math.Max(MinWidth, Math.Min(Width, area.Width));
        Height = Math.Max(MinHeight, Math.Min(Height, area.Height));
        Left = area.Left + Math.Max(0, (area.Width - Width) / 2);
        Top = area.Top + Math.Max(0, (area.Height - Height) / 2);
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        if (!IsLoaded || _vm is not { } vm) return;
        vm.OnWindowReactivated();
        if (HasTool || !vm.GlobalSettings.Download.ReadClipboard || vm.ShowQuickDownload || vm.ShowOperationPanel) return;
        try { vm.OfferClipboardResource(System.Windows.Clipboard.GetText()); }
        catch (System.Runtime.InteropServices.ExternalException) { }
    }

    private bool _waitingForTools;
    private bool _confirmingExit;
    private async void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_confirmingExit) { e.Cancel=true; return; }
        if (DataContext is MainWindowViewModel { WorldBackupWork.IsCompleted: false } pending)
        {
            e.Cancel = true;
            _confirmingExit = true;
            try { await pending.WorldBackupWork; await Dispatcher.Yield(DispatcherPriority.Background); }
            finally { _confirmingExit = false; }
            if (IsLoaded) Close();
            return;
        }
        if (DataContext is MainWindowViewModel { NeedsDownloadPrompt:true } vm)
        {
            e.Cancel=true;
            if (!IsVisible || WindowState==WindowState.Minimized) RestoreFromTray();
            if (vm.IsLaunchPromptOpen) return;
            _confirmingExit=true;
            try
            {
                if (!await vm.ConfirmDownloadExitAsync()) return;
                await Dispatcher.Yield(DispatcherPriority.Background);
            }
            catch(OperationCanceledException) { return; }
            finally { _confirmingExit=false; }
            if (IsLoaded) Close();
            return;
        }

        CancelDialogs();
        ClearTools();
        if (!_toolCleanup.IsCompleted)
        {
            e.Cancel = true;
            if (_waitingForTools) return;
            _waitingForTools = true;
            IsEnabled = false;
            await _toolCleanup;
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (IsLoaded) Close();
            return;
        }
        try
        {
            var bounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, Width, Height)
                : RestoreBounds;
            if (bounds.Width >= 600 && bounds.Height >= 400)
            {
                NexoPaths.EnsureAll();
                var state = new PersistedWindowState(bounds.Left, bounds.Top, bounds.Width, bounds.Height, WindowState == WindowState.Maximized);
                LauncherStore.Write(WindowStatePath, JsonSerializer.Serialize(state));
            }
        }
        catch { }
    }

    // During initial binding all children can be visible briefly. Materialize only the
    // requested page, never the transient visibility state supplied by WPF.
    private FrameworkElement? ActivePageHost(MainWindowViewModel vm) => vm.ActiveSubpage switch
    {
        "game_install" => ViewGameInstall,
        "resource_detail" => ViewResourceDetail,
        _ => vm.ActivePage switch
        {
            "launch" => ViewLaunch,
            "download" => ViewDownload,
            "news" => ViewNews,
            "tools" => ViewTools,
            "settings" => ViewSettings,
            _ => null
        }
    };

    private void EnsureActivePage(MainWindowViewModel vm)
    {
        if (ActivePageHost(vm) is not System.Windows.Controls.Border { Child: null } host) return;
        host.Child = host.Name switch
        {
            nameof(ViewDownload) => new DownloadHubView(),
            nameof(ViewTools) => new ToolsHubView(),
            nameof(ViewNews) => new NewsHubView(),
            nameof(ViewSettings) => new SettingsHubView(),
            nameof(ViewGameInstall) => new GameInstallSubpage(),
            nameof(ViewResourceDetail) => new ResourceDetailSubpage(),
            _ => throw new InvalidOperationException(host.Name)
        };
        if (host.Child is DownloadHubView download) download.DownloadCategories.Reselected += ReturnToTab;
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnWindowLoaded;
        EnsureReachableCaption();
        if (NexoAnimator.IsReduced || _vm?.CurrentAppearance.ShowStartupLogo == false)
        {
            StartupSplashOverlay.Visibility = Visibility.Collapsed;
            return;
        }

        SidebarPane.Opacity = TopToolbar.Opacity = PageHost.Opacity = 0;
        try
        {
            await NexoAnimator.PlaySplashIntroAsync(StartupSplashContent);
            if (!IsLoaded || Dispatcher.HasShutdownStarted) return;
            // Fade the brush rather than rasterizing and scaling the entire
            // window. The small logo retains its own independent exit motion.
            var cover = (StartupSplashOverlay.Background ?? System.Windows.Media.Brushes.Transparent).CloneCurrentValue();
            StartupSplashOverlay.Background = cover;
            var dismiss = NexoAnimator.PlaySplashDismissAsync(StartupSplashContent);
            SidebarPane.Opacity = TopToolbar.Opacity = PageHost.Opacity = 1;
            NexoAnimator.RevealStartupPage(SidebarPane, TopToolbar, PageHost, cover);
            await dismiss;
        }
        finally
        {
            SidebarPane.Opacity = TopToolbar.Opacity = PageHost.Opacity = 1;
            StartupSplashOverlay.Visibility = Visibility.Collapsed;
            StartupSplashOverlay.Background = null;
        }
    }

    private async void RefreshMemory(object? sender, EventArgs e)
    {
        if (_updatingMemory || !_memoryTimer.IsEnabled || _vm is not { } vm) return;
        _updatingMemory = true;
        try { await vm.RefreshMemoryPreviewAsync(); }
        finally { _updatingMemory = false; }
    }

    private void UpdateMemoryTimer()
    {
        var windowVisible = IsLoaded && IsVisible && WindowState != WindowState.Minimized;
        _vm?.SetVersionListVisible(windowVisible);
        var visible = windowVisible && ActiveTool == null && _vm is { IsGameRunning: false } vm &&
            (vm.ShowSettingsMainPage && vm.IsSetupLaunch ||
             vm.ShowLaunchMainPage && vm.SelectedInstance is not null && !vm.IsVersionSelectSubpage &&
             (vm.IsVersionSetupTab || vm.IsOverviewTab && vm.OverviewLayout.Memory));
        _memoryTimer.IsEnabled = visible;
        if (visible) RefreshMemory(this, EventArgs.Empty);
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        UpdateMemoryTimer();
        UpdateVideoPlayback();
        RootGrid.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
    }

    private nint GuardModalWindow(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (ActiveDialog != null && message == 0x0112) // WM_SYSCOMMAND
        {
            int command = (int)wParam & 0xfff0;
            if (command is 0xf000 or 0xf010 or 0xf030 or 0xf100 or 0xf060)
            {
                handled = true; // size, move, maximize, system menu, close
                if (command == 0xf060) ActiveDialog.RequestClose();
            }
        }
        return 0;
    }

    private void OnPreviewKeyDown(object sender, WpfKeyEventArgs e)
    {
        if (ActiveDialog is { } dialog)
        {
            if (e.Key == Key.Escape && !IsInOpenCombo(Keyboard.FocusedElement))
            {
                e.Handled = true;
                if (!e.IsRepeat) dialog.RequestClose();
            }
            else if (e.Key is Key.F5 or Key.F11 or Key.F12 || e.SystemKey == Key.Space) e.Handled = true;
            return;
        }
        if (_pendingTool != null && e.Key == Key.Escape && !e.Handled && !IsInOpenCombo(Keyboard.FocusedElement))
        {
            e.Handled = true;
            if (!e.IsRepeat) CancelPendingTool();
            return;
        }
        // An embedded editor owns its shortcuts, including Escape while recording a key.
        if (ActiveTool is { } tool)
        {
            if (!e.Handled && e.Key == Key.Escape && !IsInOpenCombo(Keyboard.FocusedElement)
                && tool is not KeysPanel { IsRecording: true })
            {
                e.Handled = true;
                if (!e.IsRepeat) tool.Close();
            }
            return;
        }
        if (e.SystemKey is Key.LeftAlt or Key.RightAlt)
        {
            e.Handled = true;
            return;
        }
        if (_vm is not { } vm || e.Handled) return;
        var modifiers = Keyboard.Modifiers;
        var focus = Keyboard.FocusedElement;
        if (IsInOpenCombo(focus)) return;
        if (modifiers == ModifierKeys.None)
        {
            switch (e.Key)
            {
                case Key.Escape:
                    e.Handled = e.IsRepeat || vm.TryBack();
                    return;
                case Key.F5:
                    if (!e.IsRepeat) _ = vm.RefreshCurrentPageAsync();
                    e.Handled = true;
                    return;
                case Key.F12 when vm.CanToggleHomeModules && !HasTool:
                    if (!e.IsRepeat) vm.ToggleHomeModulesCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.F11 when vm.ShowLaunchMainPage:
                    if (!e.IsRepeat) vm.ToggleHiddenInstancesCommand.Execute(null);
                    e.Handled = true;
                    return;
            }
        }
        if (modifiers != ModifierKeys.Control || focus is System.Windows.Controls.Primitives.TextBoxBase
            or System.Windows.Controls.PasswordBox || vm.IsLaunchPromptOpen) return;
        if (e.Key == Key.V && vm.ShowLaunchMainPage && vm.IsSavesTab &&
            !vm.IsSaveDetailsOpen && !vm.IsSaveDatapacksOpen && !vm.ShowSaveConfirmation)
        {
            if (!e.IsRepeat && vm.PasteSaveCommand.CanExecute(null)) vm.PasteSaveCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.A && !vm.IsEmbeddedModsOpen && !vm.IsResourcePreviewOpen &&
            !vm.IsSaveDetailsOpen && !vm.ShowQuickDownload)
        {
            var list = vm.ShowDownloadMainPage && vm.IsDlNavFavorites &&
                ViewDownload.Child is DownloadHubView download ? download.ResultsList
                : vm.ShowLaunchMainPage && vm.IsModsTab ? ViewLaunch.ModsListControl
                : vm.ShowLaunchMainPage && vm.IsResourcesTab ? ViewLaunch.ResourcesListControl
                : vm.ShowLaunchMainPage && vm.IsSaveDatapacksOpen ? ViewLaunch.DatapacksListControl : null;
            if (list is not { IsVisible: true, IsEnabled: true }) return;
            if (!e.IsRepeat) list.SelectAll();
            e.Handled = true;
        }
    }

    internal static bool IsInOpenCombo(IInputElement? focus) => focus switch
    {
        System.Windows.Controls.ComboBox { IsDropDownOpen: true } => true,
        System.Windows.Controls.ComboBoxItem item =>
            System.Windows.Controls.ItemsControl.ItemsControlFromItemContainer(item) is System.Windows.Controls.ComboBox { IsDropDownOpen: true },
        FrameworkElement { TemplatedParent: System.Windows.Controls.ComboBox { IsDropDownOpen: true } } => true,
        _ => false
    };

    private void OnWindowKeyDown(object sender, WpfKeyEventArgs e)
    {
        // Bubble after the focused editor and its input bindings have had priority.
        if (ActiveDialog != null)
        {
            if (!e.Handled && e.Key == Key.Escape && !e.IsRepeat)
            {
                e.Handled = true;
                ActiveDialog.RequestClose();
            }
            return;
        }
        if (HasTool || e.Handled || e.Key != Key.Enter || e.IsRepeat || Keyboard.Modifiers != ModifierKeys.None ||
            e.OriginalSource is System.Windows.Controls.Primitives.TextBoxBase or System.Windows.Controls.PasswordBox
                or System.Windows.Controls.Primitives.ButtonBase or System.Windows.Controls.Primitives.Selector
                or System.Windows.Controls.ListBoxItem or System.Windows.Controls.MenuItem) return;
        if (_vm?.TryLaunchShortcut() == true) e.Handled = true;
    }

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || e.ChangedButton is not (MouseButton.XButton1 or MouseButton.XButton2)) return;
        if (ActiveDialog is { } dialog)
        {
            e.Handled = true;
            if (e.ChangedButton == MouseButton.XButton1) dialog.RequestClose();
            return;
        }
        if (_pendingTool != null)
        {
            e.Handled = true;
            CancelPendingTool();
            return;
        }
        if (ActiveTool is KeysPanel { IsRecording: true }) return;
        if (ActiveTool is { } tool)
        {
            e.Handled = true;
            tool.Close();
        }
        else e.Handled = _vm?.TryBack(mouse: true) == true;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        ClearTools();
        if (_vm is not null)
        {
            _vm.SetVersionListVisible(false);
            _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm.SubpageReturned -= OnSubpageReturned;
        }
        _vm = DataContext as MainWindowViewModel;
        _memoryTimer.Interval = TimeSpan.FromSeconds(_vm?.LowLoadMode == true ? 4 : 1);
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnVmPropertyChanged;
            _vm.SubpageReturned += OnSubpageReturned;
            EnsureActivePage(_vm);
        }
        ApplyWindowSizeLock();
        ApplyWindowOpacity();
        RefreshWallpaper();
        UpdateMemoryTimer();
    }

    // Opaque hosts can apply a single native alpha without a per-pixel surface.
    private const int WindowExStyle = -20;
    private const int LayeredStyle = 0x80000;
    private HwndSource? _alphaTarget;

    private nint MaintainWindowAlpha(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        // While the slider is active, preserve the whole-window alpha bit on style changes
        // (resizes, DPI switches and restoring from the taskbar). All other bits are untouched.
        const int styleChanging = 0x007C;
        if (message == styleChanging && unchecked((int)wParam) == WindowExStyle && lParam != 0)
        {
            const int newStyleOffset = sizeof(int);
            var proposed = Marshal.ReadInt32(lParam, newStyleOffset);
            Marshal.WriteInt32(lParam, newStyleOffset, proposed | LayeredStyle);
            handled = true;
        }
        return 0;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowStyle(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowStyle(nint window, int index, int value);
    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(nint window, uint key, byte alpha, uint flags);

    private void ApplyWindowOpacity()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == 0) return;
        var alpha = (byte)Math.Round((_vm?.WindowAlpha ?? 1d) * 255);
        var styles = GetWindowStyle(handle, WindowExStyle);
        if (alpha < 255 && _alphaTarget == null)
        {
            if ((styles & LayeredStyle) != 0 || HwndSource.FromHwnd(handle) is not { } source) return;
            _alphaTarget = source;
            source.AddHook(MaintainWindowAlpha);
            SetWindowStyle(handle, WindowExStyle, styles | LayeredStyle);
        }
        if (_alphaTarget is null) return;
        if (SetLayeredWindowAttributes(handle, 0, alpha, 2) && alpha < 255) return;
        _alphaTarget.RemoveHook(MaintainWindowAlpha);
        _alphaTarget = null;
        SetWindowStyle(handle, WindowExStyle, GetWindowStyle(handle, WindowExStyle) & ~LayeredStyle);
        InvalidateVisual();
    }

    private void ApplyWindowSizeLock()
    {
        var locked = _vm?.CurrentAppearance.LockWindowSize == true;
        ResizeMode = locked ? ResizeMode.CanMinimize : ResizeMode.CanResize;
        MaximizeCaptionButton.IsEnabled = !locked;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not MainWindowViewModel vm) return;
        CheckToolContext(vm, e.PropertyName);
        if (e.PropertyName == nameof(MainWindowViewModel.CurrentAppearance)) ApplyWindowSizeLock();
        if (e.PropertyName == nameof(MainWindowViewModel.LowLoadMode))
        {
            RefreshWallpaper();
            _memoryTimer.Interval = TimeSpan.FromSeconds(vm.LowLoadMode ? 4 : 1);
        }
        if (e.PropertyName == nameof(MainWindowViewModel.WindowAlpha)) ApplyWindowOpacity();
        if (e.PropertyName is nameof(MainWindowViewModel.CustomBackgroundBitmap) or nameof(MainWindowViewModel.BackgroundVideo))
            RefreshWallpaper();
        else if (e.PropertyName == nameof(MainWindowViewModel.BackgroundMode)) RefreshWallpaperBrush();
        else if (e.PropertyName == nameof(MainWindowViewModel.BackgroundBlur)) RefreshWallpaperEffect();
        else if (e.PropertyName is nameof(MainWindowViewModel.IsGameRunning) or nameof(MainWindowViewModel.PauseVideoInGame))
            UpdateVideoPlayback();
        if (e.PropertyName is nameof(MainWindowViewModel.ActivePage) or nameof(MainWindowViewModel.ActiveSubpage)
            or nameof(MainWindowViewModel.ActiveInstanceTab) or nameof(MainWindowViewModel.ActiveSetupTab)
            or nameof(MainWindowViewModel.OverviewLayout)
            or nameof(MainWindowViewModel.SelectedInstance) or nameof(MainWindowViewModel.GlobalMinecraftDir))
            UpdateMemoryTimer();

        if (e.PropertyName == nameof(MainWindowViewModel.IsGameRunning))
        {
            UpdateMemoryTimer();
            RefreshWallpaperEffect();
            if (System.Windows.Application.Current is App app) app.ApplyAppearance(vm.CurrentAppearance);
            WpfUiHelper.Post(() =>
            {
                if (vm != _vm) return;
                if (vm.IsGameRunning)
                {
                    if (!_appliedLaunchAction.HasValue) ApplyPostLaunchAction(vm.ActiveWindowAction);
                }
                else if (_appliedLaunchAction is { } action)
                    RestoreOrExitAfterGame(action, vm.ReopenAfterGame);
            });
        }
        else if (e.PropertyName is nameof(MainWindowViewModel.ActivePage) or nameof(MainWindowViewModel.ActiveSubpage))
        {
            EnsureActivePage(vm);
            _returnTarget = null;
            QueueNavigationMotion();
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.IsToastVisible) && vm.IsToastVisible)
        {
            WpfUiHelper.Post(() => NexoAnimator.PlayToastDropIn(ToastOverlay));
        }
    }

    private void OnSubpageReturned()
    {
        if (_vm is null) return;
        _returnTarget = ActivePageHost(_vm);
        QueueNavigationMotion();
    }

    private void QueueNavigationMotion()
    {
        if (_pageAnimationQueued) return;
        _pageAnimationQueued = true;
        Dispatcher.InvokeAsync(() =>
        {
            _pageAnimationQueued = false;
            var returning = _returnTarget;
            _returnTarget = null;
            if (!IsVisible || _vm is not { } vm || StartupSplashOverlay.IsVisible || HasTool) return;
            var target = ActivePageHost(vm);
            if (returning != null && returning == target)
                NexoAnimator.PlayBack(target);
            else if (vm.IsInSubpage)
                NexoAnimator.PlayHorizontalSlideIn(target, offsetX: 26, durationMs: 240);
            else
                NexoAnimator.PlayPageEntrance(target, durationMs: 240);
        }, DispatcherPriority.Loaded);
    }

    private void ApplyPostLaunchAction(PostLaunchAction action)
    {
        _appliedLaunchAction = action;
        _beforeLaunch = WindowState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
        switch (action)
        {
            case PostLaunchAction.MinimizeToTray:
            case PostLaunchAction.HideAndExit:
                Hide();
                break;
            case PostLaunchAction.MinimizeToTaskbar:
                WindowState = WindowState.Minimized;
                break;
            case PostLaunchAction.ExitImmediately:
                Close();
                break;
        }
    }

    private void RestoreOrExitAfterGame(PostLaunchAction action, bool reopen)
    {
        _appliedLaunchAction = null;
        if (action == PostLaunchAction.HideAndExit && !reopen)
        {
            Close();
            return;
        }
        if (action != PostLaunchAction.KeepVisible && (!IsVisible || WindowState == WindowState.Minimized))
            RestoreFromTray();
    }

    public void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = _beforeLaunch;
        EnsureReachableCaption();
        if (ShowActivated) Activate();
    }

    internal static string? DroppedLocalPath(string? text)
    {
        if (text is not { Length: > 0 and <= 32768 } || !text.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)
            || !Uri.TryCreate(text.Trim(), UriKind.Absolute, out var address) || !address.IsFile || address.IsUnc
            || address.Host.Length != 0 || address.Fragment.Length != 0 || address.Query.Length != 0) return null;
        var path = address.LocalPath;
        return Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal)
            && !path.Any(char.IsControl) && !path.AsSpan(2).Contains(':') ? path : null;
    }

    private static string[] GetDroppedFiles(System.Windows.IDataObject data)
    {
        try
        {
            if (data.GetDataPresent(System.Windows.DataFormats.FileDrop))
                return data.GetData(System.Windows.DataFormats.FileDrop) as string[] ?? [];
            if (data.GetDataPresent(System.Windows.DataFormats.UnicodeText) &&
                DroppedLocalPath(data.GetData(System.Windows.DataFormats.UnicodeText) as string) is { } path)
                return [path];
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ArgumentException or IOException) { }
        return [];
    }

    private void OnWindowDragOver(object sender, WpfDragEventArgs e)
    {
        e.Effects = ActiveDialog == null && !HasTool && _vm is not null && GetDroppedFiles(e.Data).Length > 0
            ? System.Windows.DragDropEffects.Copy : System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnWindowDrop(object sender, WpfDragEventArgs e)
    {
        e.Handled = true;
        if (ActiveDialog != null || HasTool || _vm is not { } vm || GetDroppedFiles(e.Data) is not { Length: > 0 } files) return;
        e.Effects = System.Windows.DragDropEffects.Copy;
        await vm.ImportDroppedFilesAsync(files, this);
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
