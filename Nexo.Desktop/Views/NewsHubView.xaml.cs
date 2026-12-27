using System.Windows;
using Nexo.Desktop.ViewModels;
using WpfUserControl = System.Windows.Controls.UserControl;

namespace Nexo.Desktop.Views;

public sealed partial class NewsHubView : WpfUserControl
{
    private void CoverChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is LauncherNewsCard old) old.Dispose();
        if (sender is FrameworkElement { DataContext: LauncherNewsCard card } row && DataContext is MainWindowViewModel vm)
            vm.ShowCover(card, row.IsVisible);
    }

    private void CoverUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LauncherNewsCard card, IsVisible: false }) card.Dispose();
    }

    public NewsHubView()
    {
        InitializeComponent();
    }
}
