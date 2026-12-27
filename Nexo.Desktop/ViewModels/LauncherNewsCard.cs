using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Nexo.Core.Contracts.News;

namespace Nexo.Desktop.ViewModels;

public sealed class LauncherNewsCard(LauncherNewsItem article) : ObservableObject, IDisposable
{
    private BitmapSource? _coverImage;
    internal CancellationTokenSource? Request;

    public LauncherNewsItem Article { get; } = article;
    public string Title => Article.Title;
    public string Description => Article.Description;
    public string? Author => Article.Author;
    public string? ImageAltText => Article.ImageAltText;
    public string Url => Article.Url;
    public string PublishedLabel => Article.PublishedAt?.ToLocalTime().ToString("g") ?? "";
    public bool HasCoverImage => CoverImage is not null;

    public BitmapSource? CoverImage
    {
        get => _coverImage;
        set
        {
            if (ReferenceEquals(_coverImage, value)) return;
            SetProperty(ref _coverImage, value);
            OnPropertyChanged(nameof(HasCoverImage));
        }
    }

    public void Dispose()
    {
        Request?.Cancel();
        Request?.Dispose();
        Request = null;
        CoverImage = null;
    }
}
