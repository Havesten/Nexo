using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Windows;
using System.Windows.Media.Imaging;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using Nexo.Desktop.ViewModels;
using Nexo.Desktop.Views;
using Image = System.Windows.Controls.Image;

namespace Nexo.Desktop.Controls;

public static class ResourceArtwork
{
    private static readonly SemaphoreSlim Downloads = new(4);
    private static readonly ThumbnailCache<string, BitmapSource> Cache = new(180);
    private static readonly Dictionary<string, Task<BitmapSource>> Loading = new(StringComparer.Ordinal);

    public static readonly DependencyProperty ItemProperty = DependencyProperty.RegisterAttached(
        "Item", typeof(object), typeof(ResourceArtwork), new PropertyMetadata(null, Changed));
    public static object? GetItem(Image image) => image.GetValue(ItemProperty);
    public static void SetItem(Image image, object? item) => image.SetValue(ItemProperty, item);

    private static void Changed(DependencyObject target, DependencyPropertyChangedEventArgs e)
    {
        if (target is not Image image) return;
        if (e.OldValue == null)
        {
            image.Loaded += OnLoaded;
            image.IsVisibleChanged += Visible;
        }
        if (e.NewValue == null)
        {
            image.Loaded -= OnLoaded;
            image.IsVisibleChanged -= Visible;
            image.Source = null;
            return;
        }
        image.Source = InstanceArtwork.BuiltInIcon(Fallback(e.NewValue));
        if (image.IsLoaded && image.IsVisible) Load(image);
    }

    private static void OnLoaded(object sender, RoutedEventArgs e) => Load((Image)sender);
    private static void Visible(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && sender is Image { IsLoaded: true } image) Load(image);
    }

    internal static string Fallback(object row) => row switch
    {
        ResourceSearchItem { Loader: "gamecore" } version => version.Source switch
        {
            "快照版" or "最新快照版" => "CommandBlock", "远古版" => "CobbleStone", "愚人节版" => "GoldBlock", _ => "Grass"
        },
        ManualDownloadItem file => LoaderIcon(file.Type, file.Channel.Contains("快照")),
        GameInstallLoaderSlot slot => LoaderIcon(slot.Type, false),
        ResourceSearchItem { Loader: "shader" } or InstanceResourceEntry { Kind: InstanceResourceKind.ShaderPack } => "RedstoneLampOn",
        ResourceSearchItem { Loader: "modpack" } => "GoldBlock",
        ResourceSearchItem { Loader: "resourcepack" } or InstanceResourceEntry { Kind: InstanceResourceKind.ResourcePack } => "GrassPath",
        ResourceSearchItem { Loader: "datapack" } or InstanceResourceEntry { Kind: InstanceResourceKind.DataPack } => "CommandBlock",
        ResourceSearchItem { Loader: "world" } => "Grass",
        InstanceResourceEntry => "CobbleStone",
        _ => "Anvil"
    };

    private static string LoaderIcon(LoaderType type, bool preview) => type switch
    {
        LoaderType.Forge => "Anvil", LoaderType.LegacyFabric => "Fabric",
        LoaderType.OptiFine => "GrassPath", LoaderType.LiteLoader => "Egg",
        LoaderType.Vanilla => preview ? "CommandBlock" : "Grass",
        _ => type.ToString()
    };

    private static async void Load(Image image)
    {
        if (!image.IsVisible || GetItem(image) is not ResourceSearchItem project ||
            !Uri.TryCreate(project.IconUrl ?? project.OtherSource?.IconUrl, UriKind.Absolute, out var url) ||
            !ProjectPicture.IsAllowed(url) || Window.GetWindow(image)?.DataContext is not MainWindowViewModel vm) return;
        try
        {
            if (Cache.TryGetValue(url.AbsoluteUri, out var cached))
            {
                image.Source = cached;
                return;
            }
            await Task.Delay(70);
            if (!ReferenceEquals(GetItem(image), project) || !image.IsVisible) return;
            var bitmap = await DownloadAsync(vm.ThumbnailClient, url, CancellationToken.None);
            if (ReferenceEquals(GetItem(image), project)) image.Source = bitmap;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* Keep the category icon. */ }
    }

    // All callers use the UI dispatcher. Coalesce the same icon across list, favorites and details.
    internal static async Task<BitmapSource> DownloadAsync(HttpClient client, Uri url, CancellationToken cancellation)
    {
        var key = url.AbsoluteUri;
        if (Cache.TryGetValue(key, out var saved)) return saved;
        if (!Loading.TryGetValue(key, out var task))
        {
            task = FetchAsync(client, url);
            Loading.Add(key, task);
            _ = RememberAsync(key, task);
        }
        return await task.WaitAsync(cancellation);
    }

    private static async Task RememberAsync(string key, Task<BitmapSource> task)
    {
        try
        {
            var bitmap = await task;
            Cache.Remember(key, bitmap);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        finally { Loading.Remove(key); }
    }

    private static async Task<BitmapSource> FetchAsync(HttpClient client, Uri url)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(9));
        await Downloads.WaitAsync(limit.Token).ConfigureAwait(false);
        try { return await ScreenshotPanel.DownloadPictureAsync(client, url, true, limit.Token).ConfigureAwait(false); }
        finally { Downloads.Release(); }
    }

    internal static BitmapSource? ReadPack(InstanceResourceEntry item)
    {
        if (item.Kind is not (InstanceResourceKind.DataPack or InstanceResourceKind.ResourcePack or InstanceResourceKind.ShaderPack))
            return null;
        string[] names = ["pack.png", "icon.png", "logo.png", "shaders/pack.png", "shaders/icon.png"];
        if (item.IsDirectory)
        {
            foreach (var name in names)
            {
                var file = new FileInfo(Path.Combine(item.FilePath, name));
                if (file.Exists && file.Length is > 0 and <= 2097152) return LocalImage.Read(file.FullName, 80, 80);
            }
            return null;
        }
        using var zip = ZipFile.OpenRead(item.FilePath);
        var entry = names.Select(zip.GetEntry).FirstOrDefault(x => x != null)
            ?? zip.Entries.FirstOrDefault(e => e.FullName.Count(c => c == '/') <= 1 &&
                names.Contains(e.Name, StringComparer.OrdinalIgnoreCase));
        if (entry is not { Length: > 0 and <= 2097152 }) return null;
        using var input = entry.Open();
        var bytes = new byte[entry.Length];
        input.ReadExactly(bytes);
        using var data = new MemoryStream(bytes, false);
        return LocalImage.Decode(data, 80, 80, 16_777_216);
    }
}
