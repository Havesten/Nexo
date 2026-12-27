using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Media.Imaging;
using Nexo.Desktop.ViewModels;
using Image = System.Windows.Controls.Image;

namespace Nexo.Desktop.Views;

internal partial class PackPreviewPanel
{
    private void IconReady(object sender, RoutedEventArgs e) => DisplayIcon((Image)sender);
    private void IconChanged(object sender, DependencyPropertyChangedEventArgs e) => DisplayIcon((Image)sender);

    private async void DisplayIcon(Image target)
    {
        if (target.Tag == target.DataContext) return;
        target.Tag = null;
        target.Source = null;
        if (!target.IsLoaded || Lifetime.IsCancellationRequested || target.DataContext is not PackTree.Row { File: { } file } row) return;
        target.Tag = row;
        if (file.Project != null || file.Bundled != null)
            target.Source = Controls.InstanceArtwork.BuiltInIcon(Controls.ResourceArtwork.Fallback((object?)file.Project ?? file));
        if (!Uri.TryCreate(row.Icon, UriKind.Absolute, out var url) || !Nexo.Core.Contracts.Downloads.ProjectPicture.IsAllowed(url)) return;
        try
        {
            await Task.Delay(85, Lifetime);
            if (!target.IsLoaded || !ReferenceEquals(target.Tag, row)) return;
            var bitmap = await Controls.ResourceArtwork.DownloadAsync(_http, url, Lifetime);
            if (!Lifetime.IsCancellationRequested && ReferenceEquals(target.Tag, row)) target.Source = bitmap;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }
}
