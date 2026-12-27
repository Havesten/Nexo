using System.Windows;
using Nexo.Desktop.ViewModels;
using WpfUserControl = System.Windows.Controls.UserControl;

namespace Nexo.Desktop.Views;

public sealed partial class ResourceDetailSubpage : WpfUserControl
{
    public ResourceDetailSubpage()
    {
        InitializeComponent();
    }

    private async void PreviewGallery(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm) await vm.ShowProjectGalleryAsync(this);
    }

    private async void PreviewRelations(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm) await vm.ShowOnlineRelationsAsync(this);
    }

    private async void PreviewPack(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm) await vm.PreviewSelectedPackAsync(this);
    }

    private void OnCopyNameClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm || vm.SelectedResource is not { } r) return;
        System.Windows.Clipboard.SetText(r.DisplayTitle);
        vm.ShowToast(UiText.Get("已复制"));
    }

    private void OnCopyLinkClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        var url = vm.GetSelectedResourceWebUrl();
        if (string.IsNullOrWhiteSpace(url)) return;
        System.Windows.Clipboard.SetText(url);
        vm.ShowToast(UiText.Get("已复制"));
    }
}
