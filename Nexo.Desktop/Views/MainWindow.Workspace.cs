using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Nexo.Desktop.Controls;
using Nexo.Desktop.ViewModels;

namespace Nexo.Desktop.Views;

public sealed partial class MainWindow
{
    private sealed record ToolEntry(WorkspacePanel Tool, FrameworkElement Body, Grid Host, UIElement? Focus);
    private readonly Stack<ToolEntry> _tools = [];
    private Task _toolCleanup = Task.CompletedTask;
    private WorkspacePanel? _pendingTool;
    private Guid? _toolInstance;
    internal WorkspacePanel? ActiveTool => _tools.TryPeek(out var entry) ? entry.Tool : null;
    private bool HasTool => _tools.Count != 0 || _pendingTool != null;

    // Each body stays in its original grid. Only its content area is replaced, so the
    // sidebar, category strip, version list and current scroll offsets remain intact.
    private FrameworkElement ToolBody() => _vm switch
    {
        { ShowLaunchMainPage: true } => ViewLaunch.VersionBody,
        { ShowSettingsMainPage: true } when ViewSettings.Child is SettingsHubView settings => settings.SettingsBody,
        { IsResourceDetailSubpage: true } when ViewResourceDetail.Child is ResourceDetailSubpage detail => detail.ResourceBody,
        { ShowDownloadMainPage: true, IsDownloadResourcesSection: true } when ViewDownload.Child is DownloadHubView download => download.DownloadTabBody,
        _ => Pages
    };

    internal bool TryOpenTool(WorkspacePanel panel, FrameworkElement source)
    {
        if (_waitingForTools || panel.ResultTask.IsCompleted || panel.Parent != null ||
            ActiveTool is { } parent && parent != source) return false;
        var body = (FrameworkElement?)ActiveTool ?? ToolBody();
        if (!body.IsVisible || body.Parent is not Grid host) return false;
        CancelPendingTool();
        if (!_toolCleanup.IsCompleted)
        {
            // A second click during a rollback should open the requested editor
            // once files are available, unless the user has since navigated away.
            _toolInstance = _vm?.SelectedInstance?.Id;
            _pendingTool = panel;
            _ = OpenAfterCleanupAsync(panel, source);
            return true;
        }
        if (_tools.Count == 0)
        {
            _toolInstance = _vm?.SelectedInstance?.Id;
            if (_vm is { IsToastError: false }) _vm.IsToastVisible = false;
        }
        _tools.Push(new(panel, body, host, Keyboard.FocusedElement as UIElement));
        Grid.SetColumn(panel, Grid.GetColumn(body));
        Grid.SetRow(panel, Grid.GetRow(body));
        body.Visibility = Visibility.Collapsed;
        host.Children.Add(panel);
        UpdateToolBar();
        panel.Focus();
        NexoAnimator.PlayHorizontalSlideIn(panel, 16, 180);
        UpdateMemoryTimer();
        return true;
    }

    private async Task OpenAfterCleanupAsync(WorkspacePanel panel, FrameworkElement source)
    {
        await _toolCleanup;
        if (_pendingTool != panel) return;
        _pendingTool = null;
        if (!source.IsVisible || Window.GetWindow(source) != this || !TryOpenTool(panel, source))
            panel.Finish(false);
    }

    private void CancelPendingTool()
    {
        var pending = _pendingTool;
        _pendingTool = null;
        pending?.Finish(false);
    }

    private void UpdateToolBar()
    {
        var panel = ActiveTool;
        ToolBack.Visibility = panel is null ? Visibility.Collapsed : Visibility.Visible;
        SubpageSlot.Visibility = panel is null ? Visibility.Visible : Visibility.Collapsed;
        if (panel != null) ToolTitle.SetResourceReference(TextBlock.TextProperty, "Ui." + panel.TitleKey);
    }

    private void OnToolBack(object sender, RoutedEventArgs e) => ActiveTool?.Close();

    internal void CloseTool(WorkspacePanel panel, bool accepted = false, bool navigating = false)
    {
        if (panel != ActiveTool) return;
        CancelPendingTool();
        var entry = _tools.Pop();
        entry.Host.Children.Remove(panel);
        entry.Body.Visibility = Visibility.Visible;
        panel.Finish(accepted);
        if (!panel.ResultTask.IsCompleted)
            _toolCleanup = _toolCleanup.IsCompleted ? panel.ResultTask : Task.WhenAll(_toolCleanup, panel.ResultTask);
        UpdateToolBar();
        if (navigating) return;
        UpdateMemoryTimer();
        var parent = ActiveTool;
        Dispatcher.InvokeAsync(() =>
        {
            if (!entry.Body.IsVisible || ActiveTool != parent) return;
            if (entry.Focus is { IsVisible: true, IsEnabled: true } focus) focus.Focus();
            else parent?.Focus();
            NexoAnimator.PlayBack(entry.Body);
        }, DispatcherPriority.Loaded);
    }

    private void ClearTools()
    {
        CancelPendingTool();
        while (ActiveTool is { } panel) CloseTool(panel, navigating: true);
    }

    private void ReturnToTab()
    {
        if (!HasTool) return;
        var body = _tools.LastOrDefault()?.Body;
        ClearTools();
        UpdateMemoryTimer();
        if (body != null)
            Dispatcher.InvokeAsync(() =>
            {
                if (!HasTool && body.IsVisible) NexoAnimator.PlayBack(body);
            }, DispatcherPriority.Loaded);
    }

    // An already selected destination does not raise PropertyChanged. Treat a
    // second click on the visible navigation as a return to the original body.
    private void OnNavigationClick(object sender, RoutedEventArgs e)
    {
        if (!HasTool || _vm is not { } vm || e.OriginalSource is not System.Windows.Controls.Button { Command: { } command })
            return;
        if (command == vm.SelectMainTabCommand || command == vm.SelectSetupTabCommand ||
            command == vm.SetDownloadCenterSectionCommand || command == vm.ToggleAccountSwitcherCommand)
            ReturnToTab();
    }

    private void CheckToolContext(MainWindowViewModel vm, string? change)
    {
        if (!HasTool) return;
        var changed = change switch
        {
            nameof(vm.ActivePage) or nameof(vm.ActiveSubpage) or nameof(vm.GlobalMinecraftDir) => true,
            nameof(vm.SelectedInstance) => vm.SelectedInstance?.Id != _toolInstance,
            nameof(vm.ActiveInstanceTab) => vm.ShowLaunchMainPage,
            nameof(vm.IsAccountSwitcherOpen) => vm.IsAccountSwitcherOpen,
            nameof(vm.ActiveSetupTab) => vm.ShowSettingsMainPage,
            nameof(vm.DownloadCenterSection) or nameof(vm.DownloadCategory) => vm.ShowDownloadMainPage,
            nameof(vm.SelectedResource) => vm.IsResourceDetailSubpage,
            _ => false
        };
        if (changed)
        {
            ClearTools();
            UpdateMemoryTimer();
        }
    }
}
